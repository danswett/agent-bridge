using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class HostManagerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Network")]
    public async Task An_update_reconnects_a_closed_status_pipe_without_losing_its_original_host(int failOnRead)
    {
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            PackageHosts = () => processes.Alive.Contains(4242) ? [4242] : [],
            OtherProfiles = () => [],
            Elevated = () => false,
        };
        processes.Alive.Add(4242);
        processes.StartTimes[4242] = Make.T0;
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == failOnRead)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            return host.Status;
        });
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        var applied = false;

        await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);

        Assert.True(applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Status_recovery_is_bounded_and_never_retries_a_peer_refusal(bool refuse)
    {
        var connects = 0;
        var m = new HostManager(manager.Layout, tasks, processes, ct =>
        {
            connects++;
            if (refuse && connects > 1) { throw new LocalRefusedException("peer refused"); }
            if (connects > 3) { throw new InvalidOperationException("retry budget exceeded"); }
            return LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001");
        Hermetic(m);
        host.OnAsync(HostOps.Status, async _ =>
        {
            foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
            {
                await channel.DisposeAsync();
            }
            return host.Status;
        });
        host.Start();

        if (refuse) { await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAsync()); }
        else
        {
            // A Stop's own read is not the update's: only the update's first read may be waited out.
            Assert.False((await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync())).StatusUnreadable);
            connects = 0;
            var applied = false;
            Assert.True((await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false))).StatusUnreadable);
            Assert.False(applied);
        }

        Assert.Equal(refuse ? 2 : 3, connects);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.False(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Status_recovery_reholds_another_profile_before_applying_the_update()
    {
        await using var other = new FakeHost();
        other.Status = other.Status with { ProcessId = 4343 };
        var reads = 0;
        other.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in other.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            return other.Status;
        });
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false, null));
        other.StopsWhenAsked(_ => processes.Alive.Remove(4343));
        other.Start();
        processes.Alive.UnionWith([4242, 4343]);
        processes.StartTimes[4242] = Make.T0;
        processes.StartTimes[4343] = Make.T0.AddSeconds(1);
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => processes.Alive.ToArray(),
            OtherProfiles = () => [other.Folder],
            ConnectTo = (_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            Elevated = () => false,
        };
        var applied = false;

        await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);

        Assert.True(applied);
        Assert.NotEmpty(other.Sent(HostOps.ProbeHold));
        // A same-account participant (both signed out) leaves by its own planned stop (#6497).
        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task Status_recovery_honors_its_shared_deadline_and_the_callers_cancellation(bool callerCancels, bool replyBeforeSendCompletes)
    {
        var clock = new FakeTimeProvider(Make.T0);
        using var cancellation = new CancellationTokenSource();
        var flushingStatus = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<LocalChannel> Connect(CancellationToken ct)
        {
            if (!replyBeforeSendCompletes) { return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct); }
            var stream = await LocalClient.ConnectStreamAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
            var held = new StatusReplyBeforeFlush(stream, flushingStatus);
            var channel = new LocalChannel(held, "host", "host", "host", null);
            held.ReplyReceived = async () =>
                Assert.Equal("test.status-replied", (await channel.Events.ReadAsync().AsTask().WaitAsync(FakeHost.Patience)).Name);
            channel.Start();
            return channel;
        }
        var m = new HostManager(manager.Layout, tasks, processes, Connect,
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            ProbeCallTimeout = TimeSpan.FromMinutes(1),
        };
        Hermetic(m);
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (replyBeforeSendCompletes) { await flushingStatus.Task.WaitAsync(FakeHost.Patience); }
            if (callerCancels) { cancellation.Cancel(); }
            else { clock.Advance(TimeSpan.FromMinutes(1)); }
            return new ChannelReply(host.Status, async ch => { await ch.SendEventAsync("test.status-replied", new { }); });
        });
        host.StopsWhenAsked();
        host.Start();

        if (callerCancels) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => m.StopAsync(cancellation.Token)); }
        else { Assert.False((await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync())).StatusUnreadable); }

        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(File.Exists(StopMarker));
    }

    // A pipe can deliver the reply before its request's flush completes. The event after the
    // reply proves the read loop has received both before the held flush is allowed to finish.
    sealed class StatusReplyBeforeFlush(Stream stream, TaskCompletionSource flushingStatus) : Stream
    {
        bool status;
        public Func<Task> ReplyReceived = null!;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => stream.ReadAsync(buffer, ct);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            using var request = JsonDocument.Parse(buffer[4..]);
            status = request.RootElement.GetProperty("op").GetString() == HostOps.Status;
            await stream.WriteAsync(buffer, ct);
        }
        public override async Task FlushAsync(CancellationToken ct)
        {
            await stream.FlushAsync(ct);
            if (!status) { return; }
            flushingStatus.TrySetResult();
            await ReplyReceived();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { stream.Dispose(); }
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_host_that_exits_during_status_recovery_can_still_be_stopped_on_purpose(bool update)
    {
        var answering = true;
        var m = new HostManager(manager.Layout, tasks, processes, ct => answering
            ? LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct)
            : throw new HostNotRunningException("the host exited"),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => processes.Alive.ToArray(),
            OtherProfiles = () => [],
            Elevated = () => false,
        };
        processes.Alive.Add(4242);
        processes.StartTimes[4242] = Make.T0;
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == (update ? 2 : 1))
            {
                answering = false;
                processes.Alive.Remove(4242);
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct()) { await channel.DisposeAsync(); }
            }
            return host.Status;
        });
        host.Start();
        var applied = false;

        if (update) { await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false); }
        else { await m.StopAsync(); }

        Assert.Equal(update, applied);
        Assert.True(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }
}
