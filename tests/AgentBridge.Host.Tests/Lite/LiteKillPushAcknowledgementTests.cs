using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.Host.Tests;

[Trait("Category", "Network")]
public sealed class LiteKillPushAcknowledgementTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-kill-ack-").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    LiteKill Source(List<string> logs)
    {
        File.WriteAllText(Path.Combine(folder, LiteKill.FileName), """{"epoch":5}""");
        return new LiteKill(folder, logs.Add);
    }

    [Theory]
    [InlineData("""{"applied":false}""")]
    [InlineData("""{"applied":true}""")]
    [InlineData("""{"applied":false,"epoch":4}""")]
    [InlineData("""{"applied":true,"epoch":"5"}""")]
    public async Task A_peer_without_a_confirmed_epoch_is_retried_until_it_takes_the_kill(string firstReply)
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var a = await relay.ConnectAsync(token, "source", "host");
        var b = await relay.ConnectAsync(token, "receiver", "host");
        var logs = new List<string>();
        var source = Source(logs);
        var receiver = new LiteKill(Path.Combine(folder, "receiver"));
        var attempts = 0;
        var reply = JsonSerializer.Deserialize<JsonElement>(firstReply);
        b.Hub.Handler = (channel, op, data) =>
        {
            Assert.Equal(LiteKill.Op, op);
            return Task.FromResult<object?>(++attempts == 1
                ? reply : receiver.HandleKill(LiteChannel.Of(channel), data));
        };
        await Wait.UntilAsync(() => a.Relay.Presence.Any(p => p.Id == b.Id)
            && b.Relay.Presence.Any(p => p.Id == a.Id), "both fake hosts present");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await source.PushAsync(a.Relay, a.Hub, limit.Token);
        Assert.True(receiver.On);
        await source.PushAsync(a.Relay, a.Hub, limit.Token);

        Assert.False(receiver.On);
        Assert.Equal(5, receiver.KillEpoch);
        Assert.Equal(2, attempts);
        Assert.NotEmpty(logs);
        await source.PushAsync(a.Relay, a.Hub, limit.Token);
        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task A_peer_that_already_holds_the_epoch_is_not_told_again(long knownEpoch)
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        var a = await relay.ConnectAsync(token, "source", "host");
        var b = await relay.ConnectAsync(token, "receiver", "host");
        var logs = new List<string>();
        var source = Source(logs);
        var receiverFolder = Directory.CreateDirectory(Path.Combine(folder, "receiver")).FullName;
        File.WriteAllText(Path.Combine(receiverFolder, LiteKill.FileName), JsonSerializer.Serialize(new { epoch = knownEpoch }));
        var receiver = new LiteKill(receiverFolder);
        var attempts = 0;
        b.Hub.Handler = (channel, op, data) =>
        {
            Assert.Equal(LiteKill.Op, op);
            attempts++;
            return Task.FromResult<object?>(receiver.HandleKill(LiteChannel.Of(channel), data));
        };
        await Wait.UntilAsync(() => a.Relay.Presence.Any(p => p.Id == b.Id)
            && b.Relay.Presence.Any(p => p.Id == a.Id), "both fake hosts present");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await source.PushAsync(a.Relay, a.Hub, limit.Token);
        await source.PushAsync(a.Relay, a.Hub, limit.Token);

        Assert.Equal(1, attempts);
        Assert.Equal(knownEpoch, receiver.KillEpoch);
        Assert.Empty(logs);
    }
}
