using System.Collections.ObjectModel;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

public sealed class SessionHistoryReplayTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 5, 20, 0, 0, TimeSpan.Zero);
    static readonly string Answer = new('a', 800);

    // The fourth turn is the owner's follow-up, as in the existing #2144 Windows regression.
    static HistoryTurn[] Pattern(bool repeatedPrompts) =>
    [
        Turn("owner", "Owner question", Answer, 0, TurnKind.User),
        Turn("schedule", repeatedPrompts ? "Owner question" : "Scheduled check", "Scheduled reply", 5, TurnKind.Scheduled),
        Turn("notice", "Command finished", "Notification reply", 10, TurnKind.Notification),
        Turn("followup", repeatedPrompts ? "Owner question" : "Next question", "Fourth reply", 12, TurnKind.User),
    ];

    static HistoryTurn Turn(string id, string prompt, string reply, int seconds, TurnKind kind) => new()
    {
        Id = id,
        At = T0.AddSeconds(seconds),
        Kind = kind,
        Prompt = new HistoryPrompt
        {
            Text = prompt,
            From = kind switch { TurnKind.Scheduled => UserMessageFrom.Schedule, TurnKind.Notification => UserMessageFrom.Notification, _ => null },
        },
        Parts = [new HistoryPart
        {
            Id = $"{id}:reply", Kind = HistoryPartKind.Response, Text = reply,
            At = T0.AddSeconds(id == "owner" ? 2 : seconds),
        }],
    };

    static Session Snapshot(HistoryTurn turn, bool answered = true) => Make.Session(updated: turn.Parts[0].At) with
    {
        Activity = new Activity
        {
            Turn = turn.Id,
            UserMessage = turn.Prompt!.Text,
            UserMessageFrom = turn.Prompt.From,
            ResponseTurn = answered ? turn.Id : null,
            ResponseId = answered ? turn.Parts[0].Id : null,
            Response = answered ? turn.Parts[0].Text : null,
        },
    };

    static SessionCardViewModel Card(HostConnection connection, Session session) => new(session, new CardContext
    {
        Host = connection,
        Deliveries = new Deliveries(connection, new LockedDispatcher()),
        Folds = new FoldStore(null),
        Capabilities = () => connection.Capabilities,
    });

    static void AssertShown(SessionCardViewModel card, IReadOnlyList<HistoryTurn> expected,
        ObservableCollection<HistoryRow> shown, Dictionary<string, HistoryDisclosure> disclosures)
    {
        var rows = HistoryDraw.Rows(card.Stored!.Turns, card.UserMessage, disclosures, liveTurn: card.LiveTurn);
        HistoryRowSync.Apply(shown, rows);
        var replies = shown.SelectMany(row => row.Blocks).Select(block => block.Text);
        if (card.HasVoice)
        {
            replies = replies.Concat(MarkdownModel.Parse(card.Response).Select(block => new ConversationBlock(block).Text));
        }
        Assert.Equal(expected.SelectMany(turn => turn.Parts).Select(part => part.Text), replies);
        Assert.Equal(expected.Select(turn => turn.Id), card.Stored.Turns.Where(turn => turn.Parts.Count > 0).Select(turn => turn.Id));
        foreach (var row in shown)
        {
            var turn = expected.Single(turn => turn.Id == row.Id);
            Assert.Equal(turn.Parts.Select(part => part.Text), row.Blocks.Select(block => block.Text));
            if (turn.Kind == TurnKind.User) { Assert.Equal(turn.Prompt!.Text, row.Prompt); }
            else
            {
                Assert.Equal(turn.Prompt!.Text, row.Disclosure!.Origin.Text);
                Assert.False(row.Disclosure.Open);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_four_turn_replay_keeps_every_reply_visible_as_later_turns_start_and_stream(bool repeatedPrompts)
    {
        var turns = Pattern(repeatedPrompts);
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var card = Card(connection, Snapshot(turns[0], answered: false));
        var shown = new ObservableCollection<HistoryRow>();
        var disclosures = new Dictionary<string, HistoryDisclosure>();
        try
        {
            var owner = Snapshot(turns[0]);
            card.Update(owner with { Activity = owner.Activity with { Response = Answer[..400] } });
            card.Update(owner);
            AssertShown(card, turns[..1], shown, disclosures);
            Assert.Equal(Answer, card.Response);

            var scheduled = Snapshot(turns[1]);
            card.Update(scheduled with
            {
                Activity = scheduled.Activity with { ResponseTurn = owner.Activity.Turn, ResponseId = owner.Activity.ResponseId, Response = Answer },
            });
            AssertShown(card, turns[..1], shown, disclosures);
            var retainedOwner = Assert.Single(shown);
            card.Update(scheduled);
            AssertShown(card, turns[..2], shown, disclosures);
            Assert.Same(retainedOwner, shown[0]);

            var notified = scheduled with { UpdatedAt = turns[2].At, Activity = scheduled.Activity with { Notice = turns[2] } };
            card.Update(notified);
            AssertShown(card, turns[..3], shown, disclosures);
            var priorReplies = shown.SelectMany(row => row.Blocks).Select(block => block.Text).ToArray();
            var budgetShell = notified with
            {
                Activity = notified.Activity with { Notice = turns[2] with { Prompt = null, Parts = [], Truncated = true } },
            };
            card.Update(budgetShell);
            AssertShown(card, turns[..3], shown, disclosures);
            Assert.Equal(priorReplies, shown.SelectMany(row => row.Blocks).Select(block => block.Text));
            Assert.Same(retainedOwner, shown[0]);
            var retainedBlocks = shown.SelectMany(row => row.Blocks).ToArray();

            var followup = Snapshot(turns[3]);
            card.Update(followup with { Activity = followup.Activity with { ResponseTurn = scheduled.Activity.Turn, ResponseId = scheduled.Activity.ResponseId, Response = scheduled.Activity.Response } });
            AssertShown(card, turns[..3], shown, disclosures);
            Assert.False(card.HasVoice);
            card.Update(followup with { Activity = followup.Activity with { Response = "Fourth" } });
            AssertShown(card,
                [.. turns[..3], turns[3] with { Parts = [turns[3].Parts[0] with { Text = "Fourth" }] }],
                shown, disclosures);
            Assert.All(retainedBlocks.Zip(shown.SelectMany(row => row.Blocks)), pair => Assert.Same(pair.First, pair.Second));
            card.Update(followup);
            card.Update(followup);
            AssertShown(card, turns, shown, disclosures);
            Assert.Equal(turns.SelectMany(turn => turn.Parts).Select(part => part.Id),
                card.Stored!.Turns.SelectMany(turn => turn.Parts).Select(part => part.Id));
            Assert.Equal(Answer, shown[0].Blocks[0].Text);
            Assert.All(retainedBlocks.Zip(shown.SelectMany(row => row.Blocks)), pair => Assert.Same(pair.First, pair.Second));
        }
        finally { card.Detach(); }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopening_the_four_turn_replay_and_loading_older_pages_keeps_all_reply_identities_and_texts(bool repeatedPrompts)
    {
        var turns = Pattern(repeatedPrompts);
        await using var host = new FakeHost();
        host.Capabilities.Add(HistoryProtocol.Capability);
        host.On(HistoryProtocol.Op, data =>
        {
            var older = data.TryGetProperty("before", out var before) && before.GetString() == "older";
            return new HistoryResult
            {
                Turns = older ? turns[..2] : turns[2..],
                Before = older ? null : "older",
                Start = older ? new HistoryStart { At = T0 } : null,
            };
        });
        host.Start();
        await using var connection = host.Connect();
        await connection.WhenConnectedAsync().WaitAsync(FakeHost.Patience);
        var card = Card(connection, Snapshot(turns[3]));
        var shown = new ObservableCollection<HistoryRow>();
        var disclosures = new Dictionary<string, HistoryDisclosure>();
        try
        {
            await card.Stored!.LoadNewestAsync();
            AssertShown(card, turns[2..], shown, disclosures);
            Assert.True(card.Stored.HasOlder);
            await card.Stored.LoadOlderAsync();
            AssertShown(card, turns, shown, disclosures);
            Assert.Equal(HistoryLoad.StartReached, card.Stored.State);
            Assert.False(card.Stored.HasOlder);
            var retainedBlocks = shown.SelectMany(row => row.Blocks).ToArray();
            await card.Stored.LoadNewestAsync();
            card.Update(Snapshot(turns[3]));
            AssertShown(card, turns, shown, disclosures);
            Assert.All(retainedBlocks.Zip(shown.SelectMany(row => row.Blocks)), pair => Assert.Same(pair.First, pair.Second));
            Assert.Equal(turns.SelectMany(turn => turn.Parts).Select(part => (part.Id, part.At, part.Text)),
                card.Stored.Turns.SelectMany(turn => turn.Parts).Select(part => (part.Id, part.At, part.Text)));
            Assert.Equal(Answer, shown[0].Blocks[0].Text);
        }
        finally { card.Detach(); }
    }
}
