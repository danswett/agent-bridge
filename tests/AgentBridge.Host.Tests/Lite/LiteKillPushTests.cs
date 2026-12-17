using System.Text.Json;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class LiteKillPushTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-kill-push-").FullName;
    readonly List<(string Peer, long Epoch)> sent = [];

    public void Dispose() => Directory.Delete(folder, true);

    void Epoch(long epoch) =>
        File.WriteAllText(Path.Combine(folder, LiteKill.FileName), JsonSerializer.Serialize(new { epoch }));

    Task<bool> Tell(string peer, long epoch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        sent.Add((peer, epoch));
        return Task.FromResult(true);
    }

    [Fact]
    public async Task A_host_that_joins_after_a_successful_push_still_receives_the_kill()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a"], Tell);
        await kill.PushAsync(["a", "b"], Tell);
        Assert.Equal([("a", 5L), ("b", 5L)], sent);
    }

    [Fact]
    public async Task A_failed_peer_is_retried_without_repeating_a_successful_peer()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a", "b"], (peer, epoch, ct) =>
        {
            sent.Add((peer, epoch));
            return Task.FromResult(peer != "b");
        });
        await kill.PushAsync(["a", "b"], Tell);
        Assert.Equal([("a", 5L), ("b", 5L), ("b", 5L)], sent);
    }

    [Fact]
    public async Task A_successful_peer_is_not_told_again_until_the_epoch_rises()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a"], Tell);
        await kill.PushAsync(["a"], Tell);
        Epoch(6);
        await kill.PushAsync(["a"], Tell);
        Assert.Equal([("a", 5L), ("a", 6L)], sent);
    }

    [Fact]
    public async Task A_peer_that_leaves_and_rejoins_is_told_again()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a"], Tell);
        await kill.PushAsync([], Tell);
        await kill.PushAsync(["a"], Tell);
        Assert.Equal([("a", 5L), ("a", 5L)], sent);
    }

    [Fact]
    public async Task Forgetting_pushes_allows_current_peers_to_be_told_again()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a"], Tell);
        kill.ForgetPushed();
        await kill.PushAsync(["a"], Tell);
        Assert.Equal([("a", 5L), ("a", 5L)], sent);
    }

    [Fact]
    public async Task Forgetting_an_in_flight_push_does_not_keep_its_acknowledgement()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        await kill.PushAsync(["a"], (peer, epoch, ct) =>
        {
            kill.ForgetPushed();
            return Tell(peer, epoch, ct);
        });
        await kill.PushAsync(["a"], Tell);
        Assert.Equal([("a", 5L), ("a", 5L)], sent);
    }

    [Fact]
    public async Task Overlapping_push_rounds_do_not_duplicate_delivery()
    {
        Epoch(5);
        var kill = new LiteKill(folder);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = kill.PushAsync(["a"], (peer, epoch, ct) =>
        {
            sent.Add((peer, epoch));
            started.SetResult();
            return release.Task;
        });
        await started.Task;
        var second = kill.PushAsync(["a"], Tell);
        release.SetResult(true);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([("a", 5L)], sent);
    }

    [Fact]
    public async Task A_received_kill_is_not_forwarded_but_a_new_local_epoch_is()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var peer = new LiteChannel(AgentBridge.Transport.Wire.DeviceId(key), "host", key, "self", "account", true);
        var kill = new LiteKill(folder);
        using var request = JsonDocument.Parse("""{"epoch":5}""");
        kill.HandleKill(peer, request.RootElement);
        await kill.PushAsync(["a"], Tell);
        Assert.Empty(sent);
        Epoch(6);
        await kill.PushAsync(["a"], Tell);
        Assert.Equal([("a", 6L)], sent);
    }

    [Fact]
    public async Task No_kill_epoch_sends_nothing()
    {
        await new LiteKill(folder).PushAsync(["a"], Tell);
        Assert.Empty(sent);
    }
}
