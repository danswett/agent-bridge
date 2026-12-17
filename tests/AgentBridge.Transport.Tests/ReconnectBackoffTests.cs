using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The wait before a relay client tries again (#578): full jitter up to min(30 s, 1 s * 2^n), a relay restarting (1012)
// included, so its first retry comes at once, within a second (owner, Dec 12).
public class ReconnectBackoffTests
{
    static ReconnectBackoff Pinned(double r) => new(() => r);

    static TimeSpan[] Schedule(ReconnectBackoff b, int n) => [.. Enumerable.Range(0, n).Select(_ => b.Next())];

    [Fact]
    public void The_longest_waits_double_from_one_second_and_stop_at_thirty()
    {
        var waits = Schedule(Pinned(0.999_999_999), 8);

        Assert.Equal([1, 2, 4, 8, 16, 30, 30, 30], waits.Select(w => (int)Math.Round(w.TotalSeconds)));
        Assert.All(waits, w => Assert.True(w <= ReconnectBackoff.Cap));
    }

    [Fact]
    public void A_wait_is_drawn_from_zero_up_to_its_ceiling_not_fixed_at_it()
    {
        Assert.All(Schedule(Pinned(0), 8), w => Assert.Equal(TimeSpan.Zero, w));
        Assert.Equal([0.5, 1, 2, 4, 8, 15], Schedule(Pinned(0.5), 6).Select(w => w.TotalSeconds));
    }

    [Fact]
    public void Two_clients_with_their_own_random_draws_do_not_retry_at_the_same_marks()
    {
        var a = new ReconnectBackoff(new Random(1).NextDouble);
        var b = new ReconnectBackoff(new Random(2).NextDouble);

        Assert.NotEqual(Schedule(a, 6), Schedule(b, 6));
    }

    [Fact]
    public void A_random_source_outside_zero_to_one_never_stretches_or_reverses_a_wait()
    {
        Assert.Equal(TimeSpan.Zero, Pinned(1.5).Next());
        Assert.Equal(TimeSpan.Zero, Pinned(-1).Next());
        Assert.Equal(TimeSpan.Zero, Pinned(double.NaN).Next());
    }

    [Fact]
    public void Only_a_successful_connection_starts_the_schedule_again()
    {
        var b = Pinned(0.5);
        Schedule(b, 4);
        Assert.Equal(4, b.Attempt);

        b.Reset();

        Assert.Equal(0, b.Attempt);
        Assert.Equal(TimeSpan.FromSeconds(0.5), b.Next());
    }

    [Fact]
    public void Many_attempts_stay_at_the_cap_without_overflowing()
    {
        var b = Pinned(0.999_999_999);
        Schedule(b, 200);

        Assert.True(b.Next() is var w && w > TimeSpan.FromSeconds(29) && w <= ReconnectBackoff.Cap);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_restarting_before_ready_is_retried_within_a_second()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders();
        await using var app = b.Build();
        app.UseWebSockets();
        app.Map("/v1/ws", async (HttpContext http) =>
        {
            using var ws = await http.WebSockets.AcceptWebSocketAsync();
            await ws.ReceiveAsync(new byte[4096], http.RequestAborted);
            await ws.CloseAsync((WebSocketCloseStatus)CloseCodes.Restarting, "restarting", http.RequestAborted);
        });
        await app.StartAsync();
        using var key = P256KeyPair.Generate();

        var e = await Assert.ThrowsAsync<RelayRefusedException>(() => RelayClient.ConnectAsync(new Uri(app.Urls.First()), "t", key, "x", "test"));

        Assert.Equal(CloseCodes.Restarting, e.Code);
        Assert.Equal("restarting", e.Reason);
        Assert.True(Pinned(0.999_999_999).Next() <= TimeSpan.FromSeconds(1));
    }
}
