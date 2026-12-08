using System.Text.Json;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

// The messaging cutover must not gate kill delivery on the mode the kill just disabled.
public sealed class LiteKillCutoverTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-kill-cutover-").FullName;
    readonly List<(string Peer, long Epoch)> sent = [];

    public void Dispose() => Directory.Delete(folder, true);

    void Record(long epoch) =>
        File.WriteAllText(Path.Combine(folder, LiteKill.FileName), JsonSerializer.Serialize(new { epoch }));

    Task<bool> Tell(string peer, long epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        sent.Add((peer, epoch));
        return Task.FromResult(true);
    }

    [Theory]
    [InlineData("""{"remote":"off"}""")]
    [InlineData("""{"scope":"off"}""")]
    [InlineData("""{"scope":"same-person"}""")]
    public async Task A_restarted_host_still_pushes_its_recorded_kill_while_messaging_is_off(string settings)
    {
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName),
            $$"""{"version":1,"agentMessaging":{{settings}}}""");
        Record(5);
        var host = new LiteKill(folder);
        Assert.False(host.On);
        await host.PushAsync(["a"], Tell);

        var restarted = new LiteKill(folder);
        Assert.False(restarted.On);
        await restarted.PushAsync(["a", "b"], Tell);
        await restarted.PushAsync(["a", "b"], Tell);

        Assert.Equal([("a", 5L), ("a", 5L), ("b", 5L)], sent);
        Assert.False(restarted.On);
        Assert.Equal(5, restarted.KillEpoch);
    }

    [Fact]
    public async Task A_kill_written_after_startup_is_pushed_to_a_peer_that_appears_after_an_empty_round()
    {
        var host = new LiteKill(folder);
        await host.PushAsync(["a"], Tell);
        Assert.Empty(sent);

        Record(7);
        await host.PushAsync([], Tell);
        await host.PushAsync(["b"], Tell);
        await host.PushAsync(["b"], Tell);

        Assert.Equal([("b", 7L)], sent);
        Assert.False(host.On);
    }

    [Fact]
    public async Task A_cancelled_kill_push_keeps_its_epoch_pending_and_releases_the_next_round()
    {
        Record(5);
        var host = new LiteKill(folder);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.PushAsync(["a"], (peer, epoch, ct) =>
            {
                Assert.Equal(("a", 5L), (peer, epoch));
                Assert.Equal(cancellation.Token, ct);
                cancellation.Cancel();
                return Task.FromCanceled<bool>(ct);
            }, cancellation.Token));

        await host.PushAsync(["a"], Tell).WaitAsync(TimeSpan.FromSeconds(10));
        await host.PushAsync(["a"], Tell);
        Assert.Equal([("a", 5L)], sent);
    }

    [Fact]
    public async Task A_failed_kill_push_does_not_consume_the_epoch_or_hold_the_next_round()
    {
        Record(5);
        var host = new LiteKill(folder);
        var failure = new IOException("offline test transport failed");
        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            host.PushAsync(["a"], (_, _, _) => throw failure));
        Assert.Same(failure, thrown);

        await host.PushAsync(["a"], Tell).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([("a", 5L)], sent);
    }
}
