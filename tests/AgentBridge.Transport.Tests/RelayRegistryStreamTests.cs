using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace AgentBridge.Transport.Tests;

public sealed class RelayRegistryStreamTests
{
    static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    static JsonElement End(long revision = 0) => Json($$"""{"t":"registry","generation":"0123456789abcdef","revision":{{revision}},"known":[]}""");
    static JsonElement Delta(long revision) => Json($$$"""{"t":"registry-changed","generation":"0123456789abcdef","revision":{{{revision}}},"machine":"M","online":true,"record":{}}""");

    sealed class Fixture
    {
        public readonly Channel<TaskCompletionSource<IReadOnlyList<JsonElement>>> Reads = Channel.CreateUnbounded<TaskCompletionSource<IReadOnlyList<JsonElement>>>();
        public readonly Channel<RelayRegistrySnapshot?> Updates = Channel.CreateUnbounded<RelayRegistrySnapshot?>();
        public readonly TaskCompletionSource<string> Failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly RelayRegistryStream Stream;
        public int Subscriptions, Gets;
        public Fixture()
        {
            Stream = new(_ => { Subscriptions++; return Task.CompletedTask; }, _ =>
            {
                Interlocked.Increment(ref Gets);
                var done = new TaskCompletionSource<IReadOnlyList<JsonElement>>(TaskCreationOptions.RunContinuationsAsynchronously);
                Reads.Writer.TryWrite(done);
                return done.Task;
            }, why => Failed.TrySetResult(why));
            Stream.Changed += () => Updates.Writer.TryWrite(Stream.Snapshot);
        }
        public async Task<TaskCompletionSource<IReadOnlyList<JsonElement>>> NextRead() => await Reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<RelayRegistrySnapshot?> NextUpdate() => await Updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task Stop() { Stream.Stop(); await Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task One_subscription_and_baseline_serve_repeated_local_reads_and_unqueried_pushes()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true); f.Stream.Start(true);
            var baseline = await f.NextRead();
            f.Stream.ApplyChanged(Delta(1));
            Assert.Null(f.Stream.Snapshot);
            baseline.SetResult([End()]);
            Assert.Equal(1, (await f.NextUpdate())!.Revision);
            var snapshot = f.Stream.Snapshot;
            Assert.Same(snapshot, f.Stream.Snapshot);
            Assert.Same(snapshot, f.Stream.Snapshot);
            f.Stream.ApplyChanged(Delta(2));
            Assert.Equal(2, (await f.NextUpdate())!.Revision);
            Assert.Equal(1, f.Subscriptions);
            Assert.Equal(1, f.Gets);
        }
        finally { await f.Stop(); }
        Assert.Null(f.Stream.Snapshot);
    }

    [Fact]
    public async Task Sixteen_maximum_registry_changes_during_bootstrap_complete_without_resync()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            var baseline = await f.NextRead();
            for (var revision = 1; revision <= 16; revision++)
            {
                var json = Delta(revision).GetRawText();
                f.Stream.ApplyChanged(Json(json.Insert(1, new string(' ', AgentBridge.Protocol.RegistryStreamProtocol.MaxFrameBytes - json.Length))));
            }
            baseline.SetResult([End()]);
            Assert.Equal(16L, (await f.NextUpdate())?.Revision);
            Assert.Null(f.Stream.Error);
            Assert.False(f.Failed.Task.IsCompleted);
            Assert.Equal(1, f.Subscriptions);
            Assert.Equal(1, f.Gets);
        }
        finally { await f.Stop(); }
    }

    [Fact]
    public async Task A_gap_resyncs_once_without_resubscribing_and_disconnect_fences_late_completion()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            (await f.NextRead()).SetResult([End()]);
            Assert.NotNull(await f.NextUpdate());
            f.Stream.ApplyChanged(Delta(2));
            Assert.Null(f.Stream.Snapshot);
            var replacement = await f.NextRead();
            f.Stream.ApplyChanged(Delta(3));
            await f.Stop();
            replacement.SetResult([End(2)]);
            f.Stream.ApplyChanged(Delta(4));
            Assert.Null(f.Stream.Snapshot);
            Assert.Equal(2, f.Gets);
            Assert.Equal(1, f.Subscriptions);
        }
        finally { await f.Stop(); }
    }

    [Fact]
    public async Task A_gap_baseline_replays_its_in_flight_delta_without_a_third_fetch()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            (await f.NextRead()).SetResult([End()]);
            Assert.NotNull(await f.NextUpdate());
            f.Stream.ApplyChanged(Delta(2));
            Assert.Null(await f.NextUpdate());
            var next = await f.NextRead();
            f.Stream.ApplyChanged(Delta(3));
            next.SetResult([End(2)]);
            Assert.Equal(3, (await f.NextUpdate())!.Revision);
            Assert.Equal(2, f.Gets);
        }
        finally { await f.Stop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsupported_relays_do_not_fetch_and_bad_baselines_fail_explicitly(bool malformed)
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(malformed);
            if (malformed)
            {
                (await f.NextRead()).SetResult([]);
                Assert.Contains("invalid registry baseline", await f.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                await f.Stream.Completion;
            }
            else { Assert.Equal("unsupported", f.Stream.Error); Assert.Equal(0, f.Gets); }
            Assert.Null(f.Stream.Snapshot);
        }
        finally { await f.Stop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Baseline_accumulation_is_bounded_by_count_and_UTF8_bytes(bool bytes)
    {
        var reply = new RegistryReply(true);
        var frame = bytes ? Json(JsonSerializer.Serialize(new string('\u00e9', 1_500_000))) : End();
        if (bytes) { Assert.Throws<InvalidOperationException>(() => reply.Add(frame)); }
        else
        {
            for (var i = 0; i < 256; i++) { reply.Add(frame); }
            Assert.Throws<InvalidOperationException>(() => reply.Add(frame));
        }
    }

    [Fact]
    public async Task Socket_cancellation_reports_unavailability_without_faulting_connection_cleanup()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            (await f.NextRead()).SetException(new OperationCanceledException("socket aborted"));
            Assert.Equal("socket aborted", await f.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await f.Stream.Completion;
            Assert.Null(f.Stream.Snapshot);
        }
        finally { await f.Stop(); }
    }

    static RelayClient ClientWithCompletion(ClientWebSocket socket, Task completion)
    {
        var client = Assert.IsType<RelayClient>(Activator.CreateInstance(typeof(RelayClient),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [socket, "test-device", new Uri("https://relay.invalid")], null));
        var stream = Assert.IsType<RelayRegistryStream>(typeof(RelayClient)
            .GetField("registryStream", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
        typeof(RelayRegistryStream).GetProperty(nameof(RelayRegistryStream.Completion))!.SetValue(stream, completion);
        return client;
    }

    [Fact]
    public async Task Faulted_registry_completion_still_disposes_socket_repeatedly_and_retains_diagnostic()
    {
        using var socket = new ClientWebSocket();
        var failure = new ArgumentException("registry subscriber failed");
        var client = ClientWithCompletion(socket, Task.FromException(failure));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Record.ExceptionAsync(() => client.DisposeAsync().AsTask());
            Assert.Equal(WebSocketState.Closed, socket.State);
            Assert.Null(error);
            Assert.Equal(failure.Message, client.RegistryStreamError);
        }
    }

    [Fact]
    public async Task Faulted_registry_cleanup_does_not_replace_the_callers_original_failure()
    {
        using var socket = new ClientWebSocket();
        var client = ClientWithCompletion(socket, Task.FromException(new ArgumentException("registry subscriber failed")));
        var original = new IOException("caller failed");

        var error = await Record.ExceptionAsync(async () =>
        {
            try { throw original; }
            finally { await client.DisposeAsync(); }
        });

        Assert.Same(original, error);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completed_or_cancelled_registry_cleanup_disposes_socket_repeatedly_without_failure(bool cancelled)
    {
        using var socket = new ClientWebSocket();
        var client = ClientWithCompletion(socket, cancelled
            ? Task.FromCanceled(new CancellationToken(true)) : Task.CompletedTask);

        await client.DisposeAsync();
        await client.DisposeAsync();

        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.Equal("disconnected", client.RegistryStreamError);
    }
}
