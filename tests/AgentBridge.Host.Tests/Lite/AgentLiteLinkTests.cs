using AgentBridge.Host.Lite;
using Xunit;

public partial class AgentLiteSenderTests
{
    [Fact]
    public async Task An_opened_link_sends_once_and_closes_before_returning_the_acknowledgement()
    {
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ack = new LiteAck("delivered", null, "request", 0);
        var sends = 0;
        var closes = 0;
        var sending = RelayLiteLink.SendAfterOpenAsync(opening.Task, channel =>
        {
            Assert.Equal(42, channel);
            sends++;
            return Task.FromResult(ack);
        }, async channel =>
        {
            Assert.Equal(42, channel);
            closes++;
            closeEntered.SetResult();
            await closing.Task;
        }, default);
        try
        {
            Assert.False(sending.IsCompleted);
            Assert.Equal(0, sends);
            opening.SetResult(42);
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sending.IsCompleted);
            closing.SetResult();
            Assert.Same(ack, await sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal((1, 1), (sends, closes));
        }
        finally { opening.TrySetResult(42); closing.TrySetResult(); }
    }

    // A receipt lookup watches the mode like a send: switched off while a probe's channel is opening, the probe closes without sending.
    [Fact]
    public async Task A_lookup_switched_off_while_its_probe_opens_closes_without_sending()
    {
        using var r = new Rig();
        var probeOpening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0; var probesSent = 0;
        r.Link.Reply = (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { throw new IOException("channel lost"); }
            probeEntered.TrySetResult();
            return RelayLiteLink.SendAfterOpenAsync(probeOpening.Task, _ => { probesSent++; return Task.FromResult(new LiteAck("receipt", "delivered", "", 0)); },
                _ => { closed.TrySetResult(); return Task.CompletedTask; }, ct);
        };
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1))
        { LookupWait = TimeSpan.FromSeconds(30), LookupGap = TimeSpan.FromMilliseconds(10) };
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        r.Mode.On = false;
        var result = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
        probeOpening.TrySetResult(42);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, probesSent);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("timeout")]
    [InlineData("off")]
    public async Task Cancelling_an_opening_link_returns_promptly_then_closes_without_sending(string reason)
    {
        using var r = new Rig();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        var closes = 0;
        r.Link.Reply = (_, ct) =>
        {
            entered.SetResult();
            return RelayLiteLink.SendAfterOpenAsync(opening.Task, _ =>
            {
                sends++;
                return Task.FromResult(new LiteAck("delivered", null, "", 0));
            }, _ => { closes++; closed.SetResult(); return Task.CompletedTask; }, ct);
        };
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null,
            reason == "timeout" ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1)) { LookupGap = TimeSpan.FromMilliseconds(10) };
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "caller") { caller.Cancel(); }
            if (reason == "off") { r.Mode.On = false; }
            if (reason == "caller")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var result = await sending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(LiteKind.Unconfirmed, result.Kind);
                Assert.Equal(reason == "off" ? AgentLiteSender.ModeSwitchedOff : AgentLiteSender.TimedOut, result.Code);
            }
            Assert.False(opening.Task.IsCompleted);
            Assert.Equal((0, 0), (sends, closes));
        }
        finally
        {
            caller.Cancel();
            opening.TrySetResult(42);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal((0, 1), (sends, closes));
        // A timeout is looked up (each probe opens the link again, and none sends here); a caller's cancel or the mode going off is not.
        Assert.Equal(reason == "timeout" ? 1 + sender.LookupTries : 1, r.Link.Opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancelled_send_observes_the_exact_later_open_or_close_failure(bool failOpen)
    {
        using var r = new Rig();
        using var caller = new CancellationTokenSource();
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<AggregateException>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("late transport failure");
        var sends = 0;
        var closes = 0;
        r.Link.Reply = (_, ct) => RelayLiteLink.SendAfterOpenAsync(opening.Task, _ =>
        {
            sends++;
            return Task.FromResult(new LiteAck("delivered", null, "", 0));
        }, _ => { closes++; return Task.FromException(failure); }, ct, e => observed.TrySetResult(e));
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30));
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), caller.Token);
        try
        {
            Assert.Equal(1, r.Link.Opened);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(observed.Task.IsCompleted);
            if (failOpen) { opening.SetException(failure); }
            else { opening.SetResult(42); }
            var error = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(failure, Assert.Single(error.InnerExceptions));
            Assert.Equal(0, sends);
            Assert.Equal(failOpen ? 0 : 1, closes);
        }
        finally { opening.TrySetResult(42); }
    }

    [Fact]
    public async Task An_open_io_failure_remains_offline_and_never_sends_or_closes()
    {
        var sends = 0;
        var closes = 0;
        var failure = await Assert.ThrowsAsync<LitePeerOfflineException>(() => RelayLiteLink.SendAfterOpenAsync(
            Task.FromException<int>(new IOException("gone")), _ =>
            {
                sends++;
                return Task.FromResult(new LiteAck("delivered", null, "", 0));
            }, _ => { closes++; return Task.CompletedTask; }, default));
        Assert.Equal("gone", failure.Message);
        Assert.Equal((0, 0), (sends, closes));
    }
}
