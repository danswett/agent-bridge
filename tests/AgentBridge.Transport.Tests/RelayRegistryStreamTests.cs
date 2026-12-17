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
        public readonly List<TimeSpan> Waits = [];
        // quick: the waits between starts are recorded and end at once, so a test of several restarts takes no time.
        public Fixture(bool retry = false, bool quick = false)
        {
            Stream = new(_ => { Subscriptions++; return Task.CompletedTask; }, _ =>
            {
                Interlocked.Increment(ref Gets);
                var done = new TaskCompletionSource<IReadOnlyList<JsonElement>>(TaskCreationOptions.RunContinuationsAsynchronously);
                Reads.Writer.TryWrite(done);
                return done.Task;
            }, why => Failed.TrySetResult(why), retryOnFailure: retry,
                wait: quick ? (asked, _) => { lock (Waits) { Waits.Add(asked); } return Task.CompletedTask; } : null);
            Stream.Changed += () => Updates.Writer.TryWrite(Stream.Snapshot);
        }
        public async Task<TaskCompletionSource<IReadOnlyList<JsonElement>>> NextRead() => await Reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<RelayRegistrySnapshot?> NextUpdate() => await Updates.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task Stop() { Stream.Stop(); await Stream.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Fact]
    public async Task Failed_subscription_restarts_once_and_recovers_without_replacing_the_socket()
    {
        var f = new Fixture(retry: true);
        try
        {
            f.Stream.Start(true);
            (await f.NextRead()).SetException(new IOException("read failed"));
            Assert.Null(await f.NextUpdate());
            (await f.NextRead()).SetResult([End()]);
            Assert.NotNull(await f.NextUpdate());
            Assert.Null(f.Stream.Error);
            Assert.Equal(2, f.Subscriptions);
        }
        finally { await f.Stop(); }
    }

    // #7835: after its second failure the stream stayed down for the life of the connection.
    [Fact]
    public async Task A_stream_that_keeps_failing_is_started_again_each_time_waiting_longer_and_recovers_on_the_same_socket()
    {
        var f = new Fixture(retry: true, quick: true);
        try
        {
            f.Stream.Start(true);
            for (var failure = 1; failure <= 3; failure++)
            {
                (await f.NextRead()).SetException(new IOException("read failed"));
                Assert.Null(await f.NextUpdate());
            }
            (await f.NextRead()).SetResult([End()]);
            Assert.NotNull(await f.NextUpdate());

            Assert.Null(f.Stream.Error);
            Assert.Equal(4, f.Subscriptions);
            lock (f.Waits) { Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], f.Waits); }
        }
        finally { await f.Stop(); }
    }

    [Theory]
    [InlineData(1, 1), InlineData(4, 8), InlineData(9, 256), InlineData(10, 300), InlineData(40, 300)]
    public void The_wait_between_starts_doubles_from_a_second_and_stops_at_five_minutes(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), RelayRegistryStream.Backoff(failures));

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
    [InlineData(false, "count")]
    [InlineData(true, "count")]
    [InlineData(false, "bytes")]
    [InlineData(true, "bytes")]
    [InlineData(false, "gap")]
    [InlineData(true, "gap")]
    public async Task An_interrupted_baseline_refetches_once_without_resubscribing(bool replacement, string interruption)
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            if (replacement)
            {
                (await f.NextRead()).SetResult([End()]);
                Assert.NotNull(await f.NextUpdate());
                f.Stream.ApplyChanged(Delta(2));
                Assert.Null(await f.NextUpdate());
            }
            var baseline = await f.NextRead();
            var revision = replacement ? 2 : 0;
            var count = interruption == "count" ? 257 : interruption == "bytes" ? 17 : 1;
            for (var i = 1; i <= count; i++)
            {
                var frame = Delta(revision + i + (interruption == "gap" ? 1 : 0));
                if (interruption == "bytes")
                {
                    var json = frame.GetRawText();
                    frame = Json(json.Insert(1, new string(' ', AgentBridge.Protocol.RegistryStreamProtocol.MaxFrameBytes - json.Length)));
                }
                f.Stream.ApplyChanged(frame);
            }
            baseline.SetResult([End(revision)]);
            var retry = await f.NextRead();
            Assert.Null(f.Stream.Snapshot);
            Assert.False(f.Failed.Task.IsCompleted);
            var recoveredRevision = revision + count + 2;
            f.Stream.ApplyChanged(Delta(recoveredRevision + 1));
            retry.SetResult([End(recoveredRevision)]);
            Assert.Equal(recoveredRevision + 1, (await f.NextUpdate())!.Revision);
            Assert.Null(f.Stream.Error);
            Assert.Equal(replacement ? 3 : 2, f.Gets);
            Assert.Equal(1, f.Subscriptions);
        }
        finally { await f.Stop(); }
    }

    [Fact]
    public async Task A_second_interrupted_baseline_fails_explicitly_instead_of_fetching_forever()
    {
        var f = new Fixture();
        try
        {
            f.Stream.Start(true);
            var baseline = await f.NextRead();
            for (var i = 1; i <= 257; i++) { f.Stream.ApplyChanged(Delta(i)); }
            baseline.SetResult([End()]);
            var retry = await f.NextRead();
            f.Stream.ApplyChanged(Delta(3));
            retry.SetResult([End(1)]);
            Assert.Equal("registry baseline interrupted repeatedly", await f.Failed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await f.Stream.Completion;
            Assert.Null(f.Stream.Snapshot);
            Assert.Equal(2, f.Gets);
            Assert.Equal(1, f.Subscriptions);
        }
        finally { await f.Stop(); }
    }

    [Fact]
    public async Task A_delayed_resync_notification_cannot_invalidate_a_recovered_baseline()
    {
        var f = new Fixture();
        try
        {
            var cache = Assert.IsType<RelayRegistryCache>(typeof(RelayRegistryStream)
                .GetField("cache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(f.Stream));
            var delayedSignal = Assert.IsType<Action>(typeof(RelayRegistryCache)
                .GetField(nameof(RelayRegistryCache.ResyncNeeded), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache));
            f.Stream.Start(true);
            var baseline = await f.NextRead();
            for (var i = 1; i <= 257; i++) { f.Stream.ApplyChanged(Delta(i)); }
            baseline.SetResult([End()]);
            (await f.NextRead()).SetResult([End(257)]);
            var recovered = await f.NextUpdate();

            // The cache raises this outside its lock, so it may arrive after recovery.
            delayedSignal();
            Assert.Null(f.Stream.Error);
            Assert.Same(recovered, f.Stream.Snapshot);
            f.Stream.ApplyChanged(Delta(258));
            Assert.Equal(258, (await f.NextUpdate())!.Revision);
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
                Assert.Equal(1, f.Gets);
            }
            else { Assert.Equal("unsupported", f.Stream.Error); Assert.Equal(0, f.Gets); }
            Assert.Null(f.Stream.Snapshot);
        }
        finally { await f.Stop(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_replies_fail_only_the_read_and_release_partial_frames(bool bytes)
    {
        var reply = new RegistryReply(true);
        var frame = bytes ? Json(JsonSerializer.Serialize(new string('\u00e9', 1_500_000))) : End();
        if (!bytes) { for (var i = 0; i < 256; i++) { reply.Add(frame); } }
        Assert.Null(Record.Exception(() => reply.Add(frame)));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => reply.Done.Task);
        Assert.Equal("registry baseline too large", failure.Message);
        Assert.Empty(reply.Machines);
        reply.Add(End());
        Assert.False(reply.Done.TrySetResult(reply.Machines));
        Assert.Empty(reply.Machines);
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

    [Fact]
    public async Task Stopping_during_subscription_awaits_the_published_bootstrap_task()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var stream = new RelayRegistryStream(_ =>
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) { throw new TimeoutException("subscription was not released"); }
            return Task.CompletedTask;
        }, _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<IReadOnlyList<JsonElement>>([End()]);
        }, _ => { });
        var starting = Task.Run(() => stream.Start(true));
        Task? completion = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stream.Stop();
            completion = stream.Completion;
            Assert.False(completion.IsCompleted);
            stream.Start(true);
            Assert.Same(completion, stream.Completion);
        }
        finally
        {
            release.Set();
            await starting.WaitAsync(TimeSpan.FromSeconds(5));
            stream.Stop();
            await stream.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Same(completion, stream.Completion);
        Assert.Equal(0, reads);
        Assert.Null(stream.Snapshot);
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
    public async Task Registry_subscription_failure_does_not_abort_the_shared_socket()
    {
        using var socket = new ClientWebSocket();
        var client = ClientWithCompletion(socket, Task.CompletedTask);
        try
        {
            var stream = Assert.IsType<RelayRegistryStream>(typeof(RelayClient)
                .GetField("registryStream", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
            var failed = Assert.IsType<Action<string>>(typeof(RelayRegistryStream)
                .GetField("failed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stream));
            failed("invalid registry baseline");
            Assert.Equal(WebSocketState.None, socket.State);
        }
        finally { await client.DisposeAsync(); }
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
