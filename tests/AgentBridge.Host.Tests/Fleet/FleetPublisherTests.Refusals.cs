using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Theory]
    [InlineData("not-allowed", "not-allowed")]
    [InlineData("too-large", "too-large")]
    [InlineData("bad-record", "bad-record")]
    [InlineData("stale", "stale")]
    [InlineData("conflict", "conflict")]
    [InlineData("backpressure", "backpressure")]
    [InlineData("private prompt\npath token", "unknown")]
    [InlineData("bad-record\nprivate token", "unknown")]
    [InlineData("BAD-RECORD", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public async Task Only_closed_publication_refusal_codes_reach_host_status_and_logs(string? raw, string reason)
    {
        var logs = new List<string>();
        var publication = new FleetPublication(source, "machine", share: true, time: time, log: logs.Add);
        var error = new RegistryPublicationRefusedException(raw);
        Assert.False(await publication.PollAsync((_, _) => Task.FromException(error)));
        Assert.Equal("refused:" + reason, publication.Status.Failure);
        Assert.Equal($"fleet registry: failed; skipped invalid ids 0; failures 1; refused:{reason}", Assert.Single(logs));
        Assert.Equal("registry publication refused: " + reason, error.Message);
        Assert.Equal(reason, error.Reason);
    }

    [Fact]
    public async Task An_untyped_refusal_never_exposes_its_message_as_a_reason_code()
    {
        var logs = new List<string>();
        var publication = new FleetPublication(source, "machine", share: true, time: time, log: logs.Add);
        Assert.False(await publication.PollAsync((_, _) =>
            Task.FromException(new InvalidOperationException("registry publication refused: private token"))));
        Assert.Equal("refused", publication.Status.Failure);
        Assert.DoesNotContain("private", Assert.Single(logs));
    }

    [Fact]
    public async Task A_relay_publication_refusal_logs_its_reason_and_keeps_the_retry_backoff()
    {
        await using var relay = await TestRelay.StartAsync();
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "publisher", "host");
        var logs = new List<string>();
        var publication = new FleetPublication(source, "machine", share: true, time: time, log: logs.Add);
        var calls = 0;
        Task Refuse(JsonElement _, CancellationToken ct)
        {
            calls++;
            return host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new { privateText = "private prompt" }), ct);
        }
        Assert.False(await publication.PollAsync(Refuse));
        Assert.Equal("refused:bad-record", publication.Status.Failure);
        Assert.Contains("refused:bad-record", Assert.Single(logs));
        Assert.DoesNotContain("private", string.Join("|", logs));
        Assert.Equal(time.GetUtcNow().AddSeconds(2), publication.Status.NextRetry);
        Assert.False(await publication.PollAsync(Refuse, force: true));
        Assert.Equal(1, calls);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await publication.PollAsync(Put));
        Assert.Null(publication.Status.Failure);
        Assert.Equal(0, publication.Status.Failures);
    }
}
