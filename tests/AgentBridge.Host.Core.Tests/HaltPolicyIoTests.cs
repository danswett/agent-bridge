using System.Net;
using System.Security.Cryptography;
using AgentBridge.Host.Core.Updates;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Core.Tests;

public sealed class HaltPolicyIoTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-policy-io-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero));
    readonly Replies handler = new();
    static readonly VerifiedHaltPolicy Original = new(2349, """{"v":1,"halted":["0.1.2349"]}""", ["0.1.2349"]);
    static readonly VerifiedHaltPolicy Replacement = new(2350, """{"v":1,"halted":["0.1.2350"]}""", ["0.1.2350"]);
    string PathToState => Path.Combine(folder, ReleaseDiscovery.FileName);

    ReleaseDiscovery Discovery() => new(folder, handler, time, random: () => 0);
    static Task<VerifiedHaltPolicy> Verify(VerifiedHaltPolicy policy) => Task.FromResult(policy);
    static void AssertPolicy(VerifiedHaltPolicy expected, VerifiedHaltPolicy? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal((expected.Release, expected.Body), (actual.Release, actual.Body));
        Assert.Equal(expected.Halted, actual.Halted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_reservation_or_commit_keeps_verified_policy_and_retries_without_an_hourly_latch(bool finalCommit)
    {
        using var discovery = Discovery();
        await discovery.ReadHaltPolicyAsync((_, _) => Verify(Original));
        var saved = File.ReadAllText(PathToState);
        time.Advance(ReleaseDiscovery.PolicyInterval);
        var replace = discovery.ReplaceState;
        var writes = 0;
        discovery.ReplaceState = (path, text) =>
        {
            if (++writes == (finalCommit ? 2 : 1)) { throw new IOException("interrupted replacement"); }
            replace(path, text);
        };

        var pending = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Replacement));

        AssertPolicy(finalCommit ? Replacement : Original, pending.Policy);
        Assert.False(pending.Fresh);
        Assert.Equal(HaltPolicyPhase.RetryPending, pending.Phase);
        Assert.Equal(time.GetUtcNow() + ReleaseDiscovery.FirstBackoff, pending.RetryAt);
        Assert.Equal(finalCommit ? 2 : 1, handler.Requests);
        if (!finalCommit) { Assert.Equal(saved, File.ReadAllText(PathToState)); }
        using (var peer = Discovery())
        {
            var disk = await peer.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("reservation still holds"));
            AssertPolicy(Original, disk.Policy);
            if (finalCommit) { Assert.False(disk.Fresh); }
        }
        var requests = handler.Requests;
        time.Advance(ReleaseDiscovery.FirstBackoff - TimeSpan.FromSeconds(1));
        await discovery.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("retry is not due"));
        Assert.Equal(requests, handler.Requests);
        discovery.ReplaceState = replace;
        time.Advance(TimeSpan.FromSeconds(1));

        var invalid = await discovery.ReadHaltPolicyAsync((_, _) => throw new CryptographicException("invalid replacement"));

        AssertPolicy(finalCommit ? Replacement : Original, invalid.Policy);
        Assert.Equal(HaltPolicyPhase.RetryPending, invalid.Phase);
        Assert.NotNull(invalid.RetryAt);
        time.Advance(invalid.RetryAt.Value - time.GetUtcNow());
        var renewed = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Replacement));
        Assert.True(renewed.Fresh);
        Assert.Equal(HaltPolicyPhase.Verified, renewed.Phase);
        using var restarted = Discovery();
        var retained = await restarted.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("already saved"));
        AssertPolicy(Replacement, retained.Policy);
        Assert.True(retained.Fresh);
        Assert.Equal(renewed.At, retained.At);
        Assert.Equal(HaltPolicyPhase.Verified, retained.Phase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_interrupted_state_read_keeps_the_file_and_last_good_policy_until_a_bounded_retry(bool denied)
    {
        using var discovery = Discovery();
        var original = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Original));
        var saved = File.ReadAllText(PathToState);
        time.Advance(ReleaseDiscovery.PolicyInterval);
        var read = discovery.ReadState;
        discovery.ReadState = _ => throw (denied ? new UnauthorizedAccessException("interrupted read") : new IOException("interrupted read"));
        var requests = handler.Requests;

        var pending = await discovery.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("unknown shared budget"));

        AssertPolicy(Original, pending.Policy);
        Assert.Equal(original.At, pending.At);
        Assert.False(pending.Fresh);
        Assert.Equal(HaltPolicyPhase.RetryPending, pending.Phase);
        Assert.Equal(time.GetUtcNow() + ReleaseDiscovery.FirstBackoff, pending.RetryAt);
        Assert.Equal(saved, File.ReadAllText(PathToState));
        Assert.Equal(requests, handler.Requests);
        time.Advance(ReleaseDiscovery.FirstBackoff - TimeSpan.FromSeconds(1));
        await discovery.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("retry is not due"));
        Assert.Equal(pending.RetryAt, discovery.HaltPolicy.RetryAt);
        discovery.ReadState = read;
        time.Advance(TimeSpan.FromSeconds(1));

        var renewed = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Replacement));

        AssertPolicy(Replacement, renewed.Policy);
        Assert.True(renewed.Fresh);
        Assert.Equal(HaltPolicyPhase.Verified, renewed.Phase);
        Assert.Equal(requests + 1, handler.Requests);
    }

    [Fact]
    public async Task A_read_interrupted_before_renewal_is_due_does_not_lose_freshness_or_change_the_budget()
    {
        using var discovery = Discovery();
        var original = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Original));
        time.Advance(TimeSpan.FromMinutes(10));
        var read = discovery.ReadState;
        discovery.ReadState = _ => throw new IOException("interrupted read");

        var interrupted = await discovery.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("not due"));

        Assert.True(interrupted.Fresh);
        Assert.Equal(original.At, interrupted.At);
        Assert.Equal(HaltPolicyPhase.Verified, interrupted.Phase);
        Assert.Null(interrupted.RetryAt);
        discovery.ReadState = read;
        time.Advance(ReleaseDiscovery.FirstBackoff);
        var recovered = await discovery.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("not due"));
        Assert.True(recovered.Fresh);
        Assert.Equal(1, handler.Requests);
        time.Advance(ReleaseDiscovery.PolicyInterval - TimeSpan.FromMinutes(11));
        var renewed = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Replacement));
        AssertPolicy(Replacement, renewed.Policy);
        Assert.True(renewed.Fresh);
        Assert.Equal(2, handler.Requests);
    }

    // #6516: a caller that stops waiting mid-renewal leaves the last good policy fresh and a bounded retry, not the hourly reservation.
    [Fact]
    public async Task A_renewal_whose_caller_stops_waiting_keeps_the_good_policy_and_retries_after_a_backoff()
    {
        using var discovery = Discovery();
        var original = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Original));
        time.Advance(ReleaseDiscovery.PolicyInterval);
        using var closed = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ReadHaltPolicyAsync((_, ct) =>
        {
            closed.Cancel();
            ct.ThrowIfCancellationRequested();
            return Verify(Replacement);
        }, closed.Token));

        using var peer = Discovery();
        var kept = await peer.ReadHaltPolicyAsync((_, _) => throw new InvalidOperationException("retry is not due"));
        AssertPolicy(Original, kept.Policy);
        Assert.True(kept.Fresh);
        Assert.Equal(original.At, kept.At);
        Assert.Equal((HaltPolicyPhase.RetryPending, time.GetUtcNow() + ReleaseDiscovery.FirstBackoff), (kept.Phase, kept.RetryAt));
        time.Advance(ReleaseDiscovery.FirstBackoff);
        var renewed = await discovery.ReadHaltPolicyAsync((_, _) => Verify(Replacement));
        AssertPolicy(Replacement, renewed.Policy);
        Assert.True(renewed.Fresh);
    }

    sealed class Replies : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        }
    }

    public void Dispose()
    {
        handler.Dispose();
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }
}
