using System.Text;
using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_and_measured_context_publish_only_to_a_capable_relay(bool capable)
    {
        source.Sessions = [NewSession(1) with
        {
            Model = "gpt-6.1-sol", Context = "long",
            ContextUse = new(200000, 50000, 25, "complete"),
        }];
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put, relaySupportsModelContext: capable));
        var row = Published(sent[^1])[0];
        Assert.Equal(capable, row.TryGetProperty("model", out var model));
        Assert.Equal(capable, row.TryGetProperty("contextUse", out var usage));
        if (capable)
        {
            Assert.Equal("gpt-6.1-sol", model.GetString());
            Assert.Equal(50000, usage.GetProperty("usedTokens").GetInt64());
            Assert.Equal(25, usage.GetProperty("percent").GetDouble());
        }
        Assert.True(await publication.PollAsync(Put, force: true));
        Assert.False(Published(sent[^1])[0].TryGetProperty("model", out _));
        Assert.False(Published(sent[^1])[0].TryGetProperty("contextUse", out _));
    }

    [Fact]
    public async Task Unknown_context_is_not_inferred_from_tier_or_transcript_and_clears_previous_values()
    {
        source.Sessions = [NewSession(1) with { Model = "gpt-6.1-sol", ContextUse = new(100, 25, 25, "partial") }];
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsModelContext: true));
        source.Sessions[0] = source.Sessions[0] with { Model = null, ContextUse = null, Context = "1000000", TranscriptBytes = 500000 };
        Assert.True(await publisher.PublishAsync(Put, relaySupportsModelContext: true));
        var row = Published(sent[^1])[0];
        Assert.False(row.TryGetProperty("model", out _));
        Assert.False(row.TryGetProperty("contextUse", out _));
    }

    [Fact]
    public async Task Invalid_model_or_context_is_reported_without_leaking_it_or_refusing_healthy_rows()
    {
        var logs = new List<string>();
        source.Sessions = [NewSession(1) with { Model = new string('x', 65), ContextUse = new(100, 1, double.NaN, "complete") }];
        var publisher = new FleetPublisher(source, "machine", time: time, log: logs.Add);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsModelContext: true));
        var row = Published(sent[^1])[0];
        Assert.False(row.TryGetProperty("model", out _));
        Assert.False(row.TryGetProperty("contextUse", out _));
        Assert.Equal(["fleet model/context: invalid metadata omitted"], logs);
    }

    // N10b (#9758): a headless session's context use comes from its keeper's fresh report; a session with none stays without (never 0), and
    // a session that measures its own keeps its own.
    [Fact]
    public async Task A_headless_keepers_usage_reaches_the_row_and_none_leaves_it_out()
    {
        source.Sessions = [NewSession(1), NewSession(2), NewSession(3) with { ContextUse = new(100, 25, 25, "partial") }];
        var keeper = new ContextWindowUse(200000, 1200, 0.6, "complete");
        var publication = new FleetPublication(source, "machine", share: true, time: time,
            contextUse: id => id == source.Sessions[1].Id ? null : keeper);
        Assert.True(await publication.PollAsync(Put, relaySupportsModelContext: true));
        var rows = Published(sent[^1]).ToDictionary(r => r.GetProperty("id").GetString()!);
        JsonElement Row(int i) => rows[AgentBridge.HomeAssistant.HaContract.NodeId(source.Sessions[i].Id)["agent_bridge_".Length..]];
        Assert.Equal(1200, Row(0).GetProperty("contextUse").GetProperty("usedTokens").GetInt64());
        Assert.Equal("complete", Row(0).GetProperty("contextUse").GetProperty("coverage").GetString());
        Assert.False(Row(1).TryGetProperty("contextUse", out _));
        Assert.Equal("partial", Row(2).GetProperty("contextUse").GetProperty("coverage").GetString());
        Assert.True(await publication.PollAsync(Put, force: true));
        Assert.All(Published(sent[^1]), r => Assert.False(r.TryGetProperty("contextUse", out _)));
    }

    [Theory]
    [InlineData(16384)]
    [InlineData(98304)]
    public async Task Maximum_model_and_context_fields_stay_within_the_negotiated_record_budget(int budget)
    {
        source.Sessions = Enumerable.Range(1, 64).Select(i => NewSession(i) with
        {
            Model = new string('m', 64),
            ContextUse = new(long.MaxValue, long.MaxValue, 100, "complete"),
        }).ToList();
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsModelContext: true, relayRecordMaxBytes: budget));
        Assert.InRange(Encoding.UTF8.GetByteCount(sent[^1].GetRawText()), 1, budget);
        Assert.Equal(budget == 16384, sent[^1].GetProperty("truncated").GetBoolean());
        Assert.All(Published(sent[^1]), row => Assert.Equal(64, row.GetProperty("model").GetString()!.Length));
    }
}
