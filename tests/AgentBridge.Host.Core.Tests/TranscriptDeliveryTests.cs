using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using Xunit;

public class TranscriptDeliveryTests
{
    const string Id = "55555555-5555-4555-8555-555555555555";

    sealed record Batch(int Second, string[] Lines);
    sealed record Replay(string[] Texts, Batch[] Batches);

    static Replay Pattern(bool equalText = false)
    {
        var answer = new string('a', 800);
        string[] texts = equalText
            ? [answer, answer, answer, answer]
            : ["Preparing the answer.", answer, "Scheduled check finished.", "Notification handled."];
        return new(texts,
        [
            new(1, [Copilot.Assistant(texts[0], 1)]),
            new(2, [Copilot.Assistant(texts[1], 2), Copilot.TurnEnd(2)]),
            new(5,
            [
                Copilot.Event("user.message", new { content = "Scheduled check.", source = "schedule-4", delivery = "idle" }, 5),
                Copilot.TurnStart(5), Copilot.Assistant(texts[2], 5), Copilot.TurnEnd(5),
            ]),
            new(10,
            [
                Copilot.Event("user.message", new { content = "Synthetic completion notice.", source = "system", delivery = "idle" }, 10),
                Copilot.TurnStart(10), Copilot.Assistant(texts[3], 10), Copilot.TurnEnd(10),
            ]),
        ]);
    }

    static string Transcript(Fixture f)
    {
        var path = f.CopilotSession(Id, 100);
        f.Processes.Run(AgentKind.Copilot, 100);
        Fixture.Append(path, Copilot.User("Explain the result.", 0), Copilot.TurnStart(0));
        return path;
    }

    static T OnWire<T>(T value) where T : class => Received.Read<T>(JsonSerializer.SerializeToElement(value, ProtocolJson.Options));

    static List<SessionEvent> Drain(SessionSubscription subscription) => DiscoveryTests.Drain(subscription);

    static (string Id, string Text) LiveResponse(Session session)
    {
        var activity = session.Activity;
        if (activity.Notice is { } notice)
        {
            var part = Assert.Single(notice.Parts, p => p.Kind == HistoryPartKind.Response);
            return (part.Id, Assert.IsType<string>(part.Text));
        }
        return (Assert.IsType<string>(activity.ResponseId), Assert.IsType<string>(activity.Own?.Response ?? activity.Response));
    }

    static HistoryPart[] Responses(HistoryResult page)
    {
        Assert.Null(page.Missing);
        Assert.Null(page.Stale);
        Assert.Null(page.Unavailable);
        Assert.Null(page.Partial);
        Assert.NotNull(page.Turns);
        Assert.All(page.Turns, turn =>
        {
            Assert.Null(turn.Unreadable);
            Assert.Null(turn.Truncated);
            Assert.Null(turn.PartsMore);
        });
        var parts = page.Turns.SelectMany(t => t.Parts).Where(p => p.Kind == HistoryPartKind.Response).ToArray();
        Assert.All(parts, part => Assert.Null(part.Truncated));
        return parts;
    }

    static void Origins(IReadOnlyList<HistoryTurn> turns)
    {
        Assert.Equal([TurnKind.User, TurnKind.Scheduled, TurnKind.Notification], turns.Select(t => t.Kind));
        Assert.Equal([Fixture.T0, Fixture.T0.AddSeconds(5), Fixture.T0.AddSeconds(10)], turns.Select(t => t.At));
        Assert.Equal(["Explain the result.", "Scheduled check.", "Synthetic completion notice."], turns.Select(t => t.Prompt!.Text));
        Assert.Null(turns[0].Prompt!.From);
        Assert.Equal(UserMessageFrom.Schedule, turns[1].Prompt!.From);
        Assert.Equal("4", turns[1].Prompt!.Label);
        Assert.Equal(UserMessageFrom.Notification, turns[2].Prompt!.From);
        Assert.Equal([2, 1, 1], turns.Select(t => t.Parts.Count(p => p.Kind == HistoryPartKind.Response)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_assistant_message_reaches_the_subscriber_once_in_order_across_scheduled_and_notification_turns(bool equalText)
    {
        using var f = new Fixture();
        var path = Transcript(f);
        var replay = Pattern(equalText);
        var clockStart = f.Time.GetUtcNow();
        await using var source = f.Source();
        using var subscription = source.Subscribe();
        Assert.Equal(Events.SessionsSynced, Assert.Single(Drain(subscription)).Name);
        await source.RefreshAsync();
        Assert.Equal(Events.SessionUpsert, Assert.Single(Drain(subscription)).Name);
        var received = new List<(string Id, string Text)>();
        var revision = source.Revision;

        foreach (var batch in replay.Batches)
        {
            f.Time.SetUtcNow(clockStart.AddSeconds(batch.Second));
            Fixture.Append(path, batch.Lines);
            await source.RefreshAsync();
            var upsert = Assert.Single(Drain(subscription));
            Assert.Equal(Events.SessionUpsert, upsert.Name);
            Assert.True(upsert.Revision > revision);
            revision = upsert.Revision!.Value;
            var session = OnWire(Assert.IsType<Session>(upsert.Data));
            Assert.Equal(Id, session.Id);
            received.Add(LiveResponse(session));
            Assert.Equal(replay.Texts.Take(received.Count), received.Select(r => r.Text));

            var page = OnWire(await source.HistoryAsync(Id, null, HistoryLimits.DefaultTurns));
            var parts = Responses(page);
            Assert.Equal(received.Select(r => r.Id), parts.Select(p => p.Id));
            Assert.Equal(received.Select(r => r.Text), parts.Select(p => p.Text));
        }

        Assert.Equal(4, received.Select(r => r.Id).Distinct().Count());
        var final = OnWire(await source.HistoryAsync(Id, null, HistoryLimits.DefaultTurns));
        Origins(final.Turns!);
        Assert.Equal(replay.Texts[2], source.Get(Id)!.Activity.Own?.Response ?? source.Get(Id)!.Activity.Response);

        f.Time.Advance(TimeSpan.FromSeconds(1));
        await source.RefreshAsync();
        Assert.Empty(Drain(subscription));
        using var resumed = source.Subscribe(revision);
        Assert.True(resumed.Result.Resumed);
        Assert.Equal(Events.SessionsSynced, Assert.Single(Drain(resumed)).Name);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task A_cold_read_serves_all_four_assistant_texts_without_replacement_or_duplicates_after_restart(int limit)
    {
        using var f = new Fixture();
        var path = Transcript(f);
        var replay = Pattern();
        Fixture.Append(path, replay.Batches.SelectMany(b => b.Lines).ToArray());
        f.Time.Advance(TimeSpan.FromSeconds(10));
        HistoryPart[] original;
        await using (var source = f.Source())
        {
            await source.RefreshAsync();
            // A cold subscription is latest-state only; earlier messages travel in history pages.
            using var subscription = source.Subscribe();
            var snapshot = Drain(subscription);
            Assert.Equal([Events.SessionUpsert, Events.SessionsSynced], snapshot.Select(e => e.Name));
            Assert.Equal(replay.Texts[3], LiveResponse(OnWire(Assert.IsType<Session>(snapshot[0].Data))).Text);
            var turns = await Pages(source, limit);
            Origins(turns);
            original = turns.SelectMany(t => t.Parts).Where(p => p.Kind == HistoryPartKind.Response).ToArray();
            Assert.Equal(replay.Texts, original.Select(p => p.Text));
            Assert.Equal(4, original.Select(p => p.Id).Distinct().Count());
        }

        await using var restarted = f.Source();
        await restarted.RefreshAsync();
        var restored = await Pages(restarted, limit);
        Origins(restored);
        var replies = restored.SelectMany(t => t.Parts).Where(p => p.Kind == HistoryPartKind.Response).ToArray();
        Assert.Equal(original.Select(p => p.Id), replies.Select(p => p.Id));
        Assert.Equal(replay.Texts, replies.Select(p => p.Text));
    }

    static async Task<List<HistoryTurn>> Pages(SessionSource source, int limit)
    {
        var turns = new List<HistoryTurn>();
        string? before = null;
        for (var pageNumber = 0; pageNumber < 3; pageNumber++)
        {
            var page = OnWire(await source.HistoryAsync(Id, before, limit));
            Responses(page);
            Assert.NotEmpty(page.Turns!);
            turns.InsertRange(0, page.Turns!);
            if (page.Before is null)
            {
                Assert.NotNull(page.Start);
                Assert.Null(page.Start.Limited);
                return turns;
            }
            Assert.Null(page.Start);
            Assert.NotEqual(before, page.Before);
            before = page.Before;
        }
        Assert.Fail("The three-turn replay did not reach the start of history.");
        return turns;
    }
}
