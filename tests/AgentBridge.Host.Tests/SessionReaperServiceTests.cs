using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
using AgentBridge.Host.Supervision;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReaperServiceTests : IAsyncLifetime
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-reaper-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-11-18T05:00:00Z"));
    readonly List<string> log = [];
    static SessionReaperSettings Settings => new() { MachineId = "fixture-vm", IsVm = true, OwnerLaptop = false, Live = true };
    static SessionReaperEvidence Evidence => new(SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()), []);
    SessionReaperService Service(Func<CancellationToken, Task<SessionReaperEvidence>>? read = null,
        Func<SessionReaperSettings>? config = null) =>
        new(folder, "fixture-vm", read ?? (_ => Task.FromResult(Evidence)), config ?? (() => Settings), log.Add, clock);
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync()
    {
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Host_adapter_never_infers_a_role_from_a_builder_title()
    {
        await using var source = new Source();
        await using var service = SessionReaperHost.Create(folder, "fixture-vm", source, log.Add);
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(result.Problem);
        Assert.Null(Assert.Single(result.Kept).Role);
        Assert.False(Assert.Single(result.Kept).Eligible);
        Assert.Empty(result.Ended);
    }

    [Fact]
    public async Task Host_adapter_wakes_on_session_changes_and_stops_listening_when_disposed()
    {
        await using var source = new Source();
        var service = SessionReaperHost.Create(folder, "fixture-vm", source, log.Add);
        Assert.True(source.Watched);
        await service.DisposeAsync();
        Assert.False(source.Watched);
    }

    sealed class Source : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed;
        public bool Watched => Changed is not null;
        readonly Session session = new()
        {
            Id = SessionReaperPolicyTests.Builder().Id, Title = "SG Builder", Agent = AgentKind.Copilot,
            Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UtcNow.AddHours(-2),
            UpdatedAt = DateTimeOffset.UtcNow, Activity = new(),
        };
        public IReadOnlyList<Session> Snapshot() => [session];
        public long? StopSafetyGeneration => 0;
        public SessionStopSafetySnapshot? CaptureStopSafety() => new(0, null, [new(session, null, false, false)]);
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public Session? Get(string id) => Snapshot().SingleOrDefault(session => session.Id == id);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Even_a_live_request_only_persists_a_dry_run_and_never_ends_a_session()
    {
        await using var service = Service();
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Equal("dry-run", result.Mode);
        Assert.Empty(result.Ended);
        Assert.Equal("dry-run: eligible", Assert.Single(result.Kept).Reason);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(result.Id, json.RootElement.GetProperty("id").GetString());
        Assert.Empty(json.RootElement.GetProperty("ended").EnumerateArray());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    [Theory]
    [InlineData("intents")]
    [InlineData("host")]
    [InlineData("identity")]
    public async Task Unproved_protection_or_host_evidence_never_becomes_eligible(string missing)
    {
        var evidence = missing == "intents" ? Evidence with { StopIntents = null } : Evidence;
        var config = missing == "host" ? Settings with { IsVm = null }
            : missing == "identity" ? Settings with { MachineId = "other" } : Settings;
        await using var service = Service(_ => Task.FromResult(evidence), () => config);
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.DoesNotContain(result.Kept, row => row.Reason == "dry-run: eligible" || row.Eligible);
        Assert.Empty(result.Ended);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("incomplete")]
    [InlineData("stale")]
    [InlineData("exception")]
    [InlineData("canceled")]
    public async Task Unavailable_or_foreign_discovery_writes_an_explicit_sanitized_problem(string problem)
    {
        await using var service = Service(_ => Task.FromResult(problem switch
        {
            "foreign" => Evidence with { Snapshot = Evidence.Snapshot with { Machine = "other" } },
            "incomplete" => Evidence with { Snapshot = Evidence.Snapshot with { Complete = false, Sessions = [] } },
            "stale" => Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow().AddMinutes(-2), Sessions = [] } },
            "canceled" => throw new OperationCanceledException("private fixture detail"),
            _ => throw new IOException("private fixture detail"),
        }));
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(result.Problem);
        Assert.DoesNotContain("private fixture detail", result.Problem);
        Assert.Empty(result.Ended);
        Assert.Empty(result.Kept);
        Assert.NotEmpty(log);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Acquisition_faults_are_contained_only_when_non_fatal(bool config, bool aggregate, bool fatal)
    {
        Exception cause = fatal ? new OutOfMemoryException("private fatal detail")
            : new ApplicationException("private nonfatal detail");
        if (aggregate) { cause = new AggregateException(new ApplicationException("first fixture"), new IOException("wrapper", cause)); }
        Exception fault = config ? new InvalidOperationException("private config detail", cause)
            : new IOException("private discovery detail", cause);
        await using var service = Service(
            _ => config ? Task.FromResult(Evidence) : throw fault,
            () => config ? throw fault : Settings);
        var completed = false;
        service.Completed += _ => completed = true;
        if (fatal)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => service.CycleAsync());
            Assert.Same(fault, error);
            Assert.False(completed);
            Assert.False(Directory.Exists(folder));
            Assert.DoesNotContain(log, line => line.Contains("evidence unavailable"));
        }
        else
        {
            var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.Equal($"evidence unavailable ({fault.GetType().Name}); all sessions kept", result.Problem);
            Assert.True(completed);
            Assert.Empty(result.Kept);
            Assert.Empty(result.Ended);
            Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
        }
        Assert.DoesNotContain(log, line => line.Contains("private"));
    }

    // A cycle whose evidence read fails still prunes by the settings it read, so failed cycles never fill the receipt budget,
    // and only the reaper's own fixed fault messages are named.
    [Theory]
    [InlineData("native discovery changed", true)]
    [InlineData("private fixture detail", false)]
    public async Task A_failed_evidence_read_still_prunes_receipts_and_names_only_fixed_faults(string message, bool named)
    {
        var receipts = Directory.CreateDirectory(Path.Combine(folder, "reaper", "receipts")).FullName;
        for (var i = 0; i < 256; i++)
        {
            var file = Path.Combine(receipts, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(file, "{}");
            File.SetLastWriteTimeUtc(file, clock.GetUtcNow().UtcDateTime.AddMinutes(i - 300));
        }
        await using var service = Service(_ => throw new InvalidDataException(message));
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.Equal(named ? $"evidence unavailable (InvalidDataException: {message}); all sessions kept"
                : "evidence unavailable (InvalidDataException); all sessions kept", result.Problem);
            Assert.True(File.Exists(Path.Combine(receipts, result.Id + ".json")));
        }
        Assert.Equal(256, Directory.GetFiles(receipts, "*.json").Length);
        Assert.DoesNotContain(log, line => line.Contains("private", StringComparison.Ordinal) || line.Contains("retention full", StringComparison.Ordinal));
    }

    // #9142: a standing evidence fault is logged once per change and at most every 15 minutes, not on every pass; recovery is said once.
    [Fact]
    public async Task A_standing_evidence_fault_is_logged_once_per_change_not_every_pass()
    {
        Exception? fault = new InvalidDataException("discovery incomplete or stale");
        await using var service = Service(_ => fault is { } f ? throw f
            : Task.FromResult(Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow() } }));
        int Logged() => log.Count(line => line.Contains("evidence unavailable", StringComparison.Ordinal));
        for (var pass = 0; pass < 5; pass++) { await service.CycleAsync(); clock.Advance(TimeSpan.FromMinutes(1)); }
        Assert.Equal(1, Logged());
        fault = new IOException("private fixture detail");
        await service.CycleAsync();
        Assert.Equal(2, Logged());
        clock.Advance(TimeSpan.FromMinutes(15));
        await service.CycleAsync();
        Assert.Equal(3, Logged());
        fault = null;
        await service.CycleAsync(); await service.CycleAsync();
        Assert.Single(log, line => line.Contains("evidence available again", StringComparison.Ordinal));
        fault = new IOException("private fixture detail");
        await service.CycleAsync();
        Assert.Equal(4, Logged());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stalled_config_or_snapshot_times_out_blocks_overlap_and_does_not_hold_shutdown(bool config)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        void Stall()
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        }
        await using var service = Service(_ =>
        {
            if (!config) { Stall(); }
            return Task.FromResult(Evidence);
        }, () => { if (config) { Stall(); } return Settings; });
        var cycle = service.CycleAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(await service.CycleAsync());
            clock.Advance(TimeSpan.FromMinutes(2));
            var result = Assert.IsType<SessionReaperReceipt>(await cycle.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.NotNull(result.Problem);
            Assert.Empty(result.Kept);
            var blocked = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.NotNull(blocked.Problem);
            Assert.Equal(1, calls);
            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cycle.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Late_evidence_is_discarded_even_if_the_reader_ignores_cancellation()
    {
        await using var service = Service(_ =>
        {
            clock.Advance(TimeSpan.FromMinutes(3));
            return Task.FromResult(Evidence);
        });
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(result.Problem);
        Assert.Empty(result.Kept);
        Assert.Empty(result.Ended);
    }

    [Fact]
    public async Task Host_lifetime_starts_once_waits_for_a_change_after_the_one_minute_floor_and_cancels_pending_reads()
    {
        using var stop = new CancellationTokenSource();
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var service = new SessionReaperService(folder, "fixture-vm", async ct =>
        {
            if (Interlocked.Increment(ref calls) > 1)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return Evidence;
        }, () => Settings, log.Add, clock, stop.Token);
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start(); service.Start();
        await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        service.Nudge();
        clock.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(100);
        Assert.Equal(1, calls);
        await Drive(entered.Task);
        await stop.CancelAsync();
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(receipts.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, calls);
    }

    // Moves fake time in small steps, so a timer registered after a step is still reached.
    async Task Drive(Task until, int seconds = 1)
    {
        for (var i = 0; i < 3600 && !until.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            await Task.Delay(5);
        }
        await until.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(null, 15)]
    [InlineData(-25, 5)]
    [InlineData(-10, 15)]
    public async Task Settled_pass_sleeps_until_a_threshold_falls_due_or_the_safety_bound(int? idleMinutes, int wakeMinutes)
    {
        var reads = Channel.CreateUnbounded<DateTimeOffset>();
        var start = clock.GetUtcNow();
        await using var service = Service(_ =>
        {
            reads.Writer.TryWrite(clock.GetUtcNow());
            var now = clock.GetUtcNow();
            var row = SessionReaperPolicyTests.Builder() with { At = now,
                IdleSince = idleMinutes is { } minutes ? start.AddMinutes(minutes) : now.AddHours(-2) };
            return Task.FromResult(Evidence with { Snapshot = Evidence.Snapshot with { At = now, Sessions = [row] } });
        });
        service.Start();
        await reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var second = reads.Reader.ReadAsync().AsTask();
        await Drive(second);
        Assert.InRange(await second - start, TimeSpan.FromMinutes(wakeMinutes), TimeSpan.FromMinutes(wakeMinutes).Add(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Failed_pass_keeps_the_one_minute_retry()
    {
        var reads = Channel.CreateUnbounded<DateTimeOffset>();
        var start = clock.GetUtcNow();
        await using var service = Service(_ =>
        {
            reads.Writer.TryWrite(clock.GetUtcNow());
            throw new IOException("fixture");
        });
        service.Start();
        await reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var second = reads.Reader.ReadAsync().AsTask();
        await Drive(second);
        Assert.InRange(await second - start, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Discovery_failure_is_receipted_and_the_next_scheduled_cycle_recovers()
    {
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        var calls = 0;
        await using var service = Service(_ => Interlocked.Increment(ref calls) == 1
            ? throw new System.ComponentModel.Win32Exception("private fixture detail")
            : Task.FromResult(Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow(),
                Sessions = [SessionReaperPolicyTests.Builder() with { At = clock.GetUtcNow() }] } }));
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start();
        var failed = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(failed.Problem);
        Assert.DoesNotContain("private fixture detail", failed.Problem);
        clock.Advance(TimeSpan.FromMinutes(15));
        var recovered = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(recovered.Problem);
        Assert.Single(recovered.Kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Blocking_config_or_snapshot_cannot_hold_shutdown(bool blockConfig)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Block()
        {
            entered.TrySetResult(Thread.CurrentThread);
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        }
        await using var service = Service(
            _ => { if (!blockConfig) { Block(); } return Task.FromResult(Evidence); },
            () => { if (blockConfig) { Block(); } return Settings; });
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start();
        try
        {
            var reader = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(reader.IsThreadPoolThread);
            Assert.True(reader.IsBackground);
            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(receipts.Reader.TryRead(out _));
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Throwing_subscriber_is_logged_without_blocking_other_subscribers_or_later_ticks(bool wrapped)
    {
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        var failures = Channel.CreateUnbounded<string>();
        await using var service = new SessionReaperService(folder, "fixture-vm",
            _ => Task.FromResult(Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow() } }),
            () => Settings, line => { if (line.Contains("subscriber unavailable")) { failures.Writer.TryWrite(line); } }, clock);
        var fault = new ApplicationException("private subscriber detail");
        service.Completed += _ => throw (wrapped ? new AggregateException(fault) : fault);
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start();
        var failure = await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain("private subscriber detail", failure);
        var first = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(first.Problem);
        clock.Advance(TimeSpan.FromMinutes(15));
        var next = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(next.Problem);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Empty(next.Ended);
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wrapped_fatal_subscriber_faults_escape_before_other_subscribers_run(bool aggregate)
    {
        await using var service = Service();
        var fatal = new OutOfMemoryException("private subscriber detail");
        Exception fault = aggregate
            ? new AggregateException(new ApplicationException("nonfatal fixture"),
                new AggregateException(new ApplicationException("wrapper", fatal)))
            : new ApplicationException("wrapper", fatal);
        var completed = false;
        service.Completed += _ => throw fault;
        service.Completed += _ => completed = true;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => service.CycleAsync());
        Assert.Same(fault, error);
        Assert.False(completed);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
        Assert.DoesNotContain(log, line => line.Contains("subscriber unavailable"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_callback_faults_are_contained_only_when_non_fatal(bool fatal)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception fault = fatal ? new OutOfMemoryException("private callback detail")
            : new ApplicationException("private callback detail");
        await using var service = Service(async ct =>
        {
            var pending = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            using var callback = ct.Register(() => throw fault);
            entered.TrySetResult();
            await pending;
            return Evidence;
        });
        var cycle = service.CycleAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (fatal)
            {
                var error = await Assert.ThrowsAsync<AggregateException>(() =>
                    service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Contains(error.Flatten().InnerExceptions, inner => ReferenceEquals(inner, fault));
                Assert.DoesNotContain(log, line => line.Contains("cancellation unavailable"));
            }
            else
            {
                await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Contains(log, line => line.Contains("cancellation unavailable (AggregateException)"));
            }
            Assert.DoesNotContain(log, line => line.Contains("private callback detail"));
        }
        finally
        {
            await service.DisposeAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    [Fact]
    public async Task Unexpected_cycle_failure_is_logged_and_the_next_tick_recovers()
    {
        var failures = Channel.CreateUnbounded<string>();
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        var calls = 0;
        await using var service = new SessionReaperService(folder, "fixture-vm",
            _ => Task.FromResult(Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow() } }),
            () => Interlocked.Increment(ref calls) == 1 ? throw new FormatException("private config detail") : Settings,
            line => { if (line.Contains("cycle unavailable")) { failures.Writer.TryWrite(line); } }, clock);
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start();
        var failure = await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain("private config detail", failure);
        Assert.False(receipts.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMinutes(15));
        var recovered = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(recovered.Problem);
        Assert.Empty(recovered.Ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requested_cancellation_is_not_an_evidence_failure_receipt(bool shutdown)
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new SessionReaperService(folder, "fixture-vm", async ct =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Evidence;
        }, () => Settings, log.Add, clock, shutdown ? cancel.Token : default);
        var completed = false;
        service.Completed += _ => completed = true;
        var cycle = service.CycleAsync(shutdown ? default : cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(completed);
        Assert.False(Directory.Exists(folder));
        Assert.DoesNotContain(log, line => line.Contains("evidence unavailable"));
    }

    [Fact]
    public async Task Faulted_loop_is_logged_during_disposal_without_replacing_the_callers_error()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new SessionReaperService(folder, "fixture-vm", _ => Task.FromResult(Evidence),
            () => Settings, line =>
            {
                if (line.Contains("loop unavailable")) { log.Add(line); }
                else { entered.TrySetResult(); throw new InvalidOperationException("private logger detail"); }
            }, clock);
        var callerError = new IOException("caller fixture");
        var error = await Assert.ThrowsAsync<IOException>(async () =>
        {
            try
            {
                service.Start();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                throw callerError;
            }
            finally { await service.DisposeAsync(); }
        });
        Assert.Same(callerError, error);
        Assert.Contains(log, line => line.Contains("loop unavailable (InvalidOperationException)"));
        Assert.DoesNotContain(log, line => line.Contains("private logger detail"));
    }

    [Fact]
    public async Task Non_io_receipt_failure_is_logged_and_does_not_break_later_ticks_or_shutdown()
    {
        var failures = Channel.CreateUnbounded<string>();
        await using var service = new SessionReaperService(folder + "\0", "fixture-vm",
            _ => Task.FromResult(Evidence), () => Settings,
            line => { if (line.Contains("cycle unavailable")) { failures.Writer.TryWrite(line); } }, clock);
        service.Start();
        await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMinutes(15));
        await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Receipt_io_failure_is_not_reported_as_a_successful_cycle()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "reaper"), "blocked");
        await using var service = Service();
        var completed = false;
        service.Completed += _ => completed = true;
        await Assert.ThrowsAnyAsync<IOException>(() => service.CycleAsync());
        Assert.False(completed);
        Assert.Contains(log, line => line.Contains("receipt unavailable", StringComparison.Ordinal));
    }

    string SeedReceipt(DateTimeOffset at, long bytes = 2)
    {
        var directory = Path.Combine(folder, "reaper", "receipts");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        using (var file = File.Create(path)) { file.SetLength(bytes); }
        File.SetLastWriteTimeUtc(path, at.UtcDateTime);
        return path;
    }

    [Theory]
    [InlineData("age", "id")]
    [InlineData("count", "filename")]
    [InlineData("bytes", "absolute")]
    [InlineData("age", "relative")]
    public async Task Receipt_retention_bounds_history_without_deleting_approval_or_unrelated_files(string bound, string reference)
    {
        var now = clock.GetUtcNow();
        var pinned = SeedReceipt(now.AddDays(-10));
        var removable = SeedReceipt(bound == "age" ? now.AddDays(-8) : now.AddMinutes(-1),
            bound == "bytes" ? 16 * 1024 * 1024 : 2);
        if (bound == "count") { for (var i = 0; i < 254; i++) { SeedReceipt(now); } }
        var unrelated = Path.Combine(Path.GetDirectoryName(pinned)!, "notes.json");
        File.WriteAllText(unrelated, "keep");
        var approval = reference switch
        {
            "id" => Path.GetFileNameWithoutExtension(pinned),
            "filename" => Path.GetFileName(pinned),
            "relative" => Path.Combine("reaper", "receipts", Path.GetFileName(pinned)),
            _ => pinned,
        };
        await using var service = Service(config: () => Settings with { ApprovedReceipt = approval });
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(result.Problem);
        Assert.True(File.Exists(pinned));
        Assert.Equal(2, new FileInfo(pinned).Length);
        Assert.False(File.Exists(removable));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        var receipts = Directory.GetFiles(Path.GetDirectoryName(pinned)!, "*.json")
            .Where(file => file != unrelated).ToArray();
        Assert.Contains(receipts, file => Path.GetFileNameWithoutExtension(file) == result.Id);
        Assert.True(receipts.Length <= 256);
        Assert.True(receipts.Sum(file => new FileInfo(file).Length) <= 16 * 1024 * 1024);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Full_receipt_budget_refuses_growth_when_approval_is_pinned_or_unknown(bool unknown)
    {
        var pinned = SeedReceipt(clock.GetUtcNow().AddDays(-10), 16 * 1024 * 1024);
        await using var service = Service(config: () => unknown ? throw new IOException("fixture")
            : Settings with { ApprovedReceipt = pinned });
        var completed = false;
        service.Completed += _ => completed = true;
        await Assert.ThrowsAnyAsync<IOException>(() => service.CycleAsync());
        Assert.False(completed);
        Assert.Equal(pinned, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(pinned)!)));
        Assert.Equal(16 * 1024 * 1024, new FileInfo(pinned).Length);
        Assert.Contains(log, line => line.Contains("receipt unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unavailable_discovery_preserves_unknown_approval_and_can_receipt_within_budget()
    {
        var pinned = SeedReceipt(clock.GetUtcNow().AddDays(-10));
        await using var service = Service(_ => throw new IOException("fixture"),
            () => Settings with { ApprovedReceipt = pinned });
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(result.Problem);
        Assert.True(File.Exists(pinned));
        Assert.Equal(2, Directory.GetFiles(Path.GetDirectoryName(pinned)!, "*.json").Length);
    }

    static readonly SessionHealthIdentity Target = new("fixture", Guid.NewGuid(),
        SessionReaperPolicyTests.Builder().Id, Guid.NewGuid(), new(42, DateTimeOffset.Parse("2026-11-18T04:00:00Z")));
    static readonly Guid HealthRun = Guid.NewGuid();
    long healthRevision;
    SessionReaperEvidence Unresponsive() => Unresponsive(Target, null);
    SessionReaperEvidence Unresponsive(SessionHealthIdentity target, DateTimeOffset? since)
    {
        var revision = ++healthRevision;
        var now = clock.GetUtcNow();
        return Evidence with { Snapshot = Evidence.Snapshot with { At = now,
                Sessions = [.. Evidence.Snapshot.Sessions.Select(row => row with { At = now })] },
            Health = [new(target, new(target, HealthRun, revision, revision, now, now.AddMinutes(1))
                { Complete = true, BoundedProbeExhausted = true, Since = since })] };
    }

    // The lane journal's keyed notice id, modelled: a key files once, and a repeat, even from a new host run, is Known.
    readonly Dictionary<string, int> notices = [];
    readonly List<AgentAuditEntry> audit = [];
    SystemNotice Notify(string session, string key, string text, SessionProcess observed)
    {
        Assert.Equal(Target.Session, session);
        Assert.Equal(Target.Process, observed);
        Assert.StartsWith("Supervisor", text, StringComparison.Ordinal);
        notices[key] = notices.GetValueOrDefault(key) + 1;
        return new(notices[key] == 1 ? SystemNoticeOutcome.Filed : SystemNoticeOutcome.Known);
    }
    SessionReaperService Supervised(Func<SessionReaperEvidence> evidence, Func<SessionReaperSettings> config,
        Func<AgentAuditEntry, bool>? append = null)
    {
        var service = Service(_ => Task.FromResult(evidence()), config);
        service.Actions = SessionReaperHost.Actions(config, append ?? (entry => { audit.Add(entry); return true; }), log.Add,
            new SupervisorNoticeBoundary(Notify));
        return service;
    }
    static SessionReaperSettings Acting => Settings with { StalePolicy = true, SupervisorActions = true };

    [Fact]
    public async Task A_stale_notice_is_filed_once_per_episode_and_not_again_after_a_host_restart()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        await using (var first = Supervised(() => Unresponsive(Target, since), () => Acting))
        {
            await first.CycleAsync();
            clock.Advance(TimeSpan.FromMinutes(15));
            var due = Assert.IsType<SessionReaperReceipt>(await first.CycleAsync());
            Assert.Equal("notice filed", Assert.Single(due.Stale!, intent => intent.Operation == "notify-session").Reason);
            Assert.Contains(log, line => line == "session reaper stale: intents=2; notices filed=1");
            clock.Advance(TimeSpan.FromMinutes(1));
            var later = Assert.IsType<SessionReaperReceipt>(await first.CycleAsync());
            Assert.Equal("notice already filed", Assert.Single(later.Stale!, intent => intent.Operation == "notify-session").Reason);
        }
        // A restarted host has a new run and a new entry time; the episode is named by what outlives it.
        var restarted = Target with { HostRun = Guid.NewGuid() };
        await using (var second = Supervised(() => Unresponsive(restarted, since), () => Acting))
        {
            await second.CycleAsync();
            clock.Advance(TimeSpan.FromMinutes(15));
            await second.CycleAsync();
        }
        Assert.Equal(2, Assert.Single(notices).Value);
        Assert.Equal(2, audit.Count(entry => entry is { Principal: "supervisor:local", Action: "supervisor.notify", Outcome: "requested" }));
        Assert.All(audit, entry => Assert.Equal("supervisor.notify", entry.Action));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task No_stale_notice_is_filed_while_off_or_without_a_native_episode_start(bool stale, bool actions, bool native)
    {
        var since = native ? clock.GetUtcNow().AddMinutes(-1) : (DateTimeOffset?)null;
        await using var service = Supervised(() => Unresponsive(Target, since),
            () => Settings with { StalePolicy = stale, SupervisorActions = actions });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(20));
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(notices);
        Assert.Empty(audit);
        Assert.DoesNotContain(log, line => line.Contains("supervisor action", StringComparison.Ordinal));
        Assert.All(due.Stale ?? [], intent => Assert.StartsWith("dry-run:", intent.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_stale_episode_files_a_new_notice()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        await using var service = Supervised(() => Unresponsive(Target, since), () => Acting);
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        await service.CycleAsync();
        // The session moved on and stalled again: its native state start is new.
        since = clock.GetUtcNow();
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        await service.CycleAsync();
        Assert.Equal(2, notices.Count);
        Assert.All(notices.Values, count => Assert.Equal(1, count));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_switch_turned_off_while_evidence_is_read_refuses_the_notice(bool stale, bool actions)
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        var current = Acting;
        var reads = 0;
        await using var service = Supervised(() =>
        {
            // The pass has already loaded settings with both switches on; the owner turns one off mid-read.
            if (++reads == 2) current = Acting with { StalePolicy = stale, SupervisorActions = actions };
            return Unresponsive(Target, since);
        }, () => current);
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(notices);
        Assert.Equal("notice refused (disabled)", Assert.Single(due.Stale!, intent => intent.Operation == "notify-session").Reason);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_switch_turned_off_while_the_attempt_is_audited_refuses_the_notice(bool stale, bool actions)
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        var current = Acting;
        await using var service = Supervised(() => Unresponsive(Target, since), () => current, entry =>
        {
            audit.Add(entry);
            if (entry.Outcome == "attempted") current = Acting with { StalePolicy = stale, SupervisorActions = actions };
            return true;
        });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(notices);
        Assert.Equal("notice refused (disabled)", Assert.Single(due.Stale!, intent => intent.Operation == "notify-session").Reason);
        Assert.Equal(["attempted", "refused"], audit.Select(entry => entry.Outcome));
        Assert.Single(audit.Select(entry => entry.Request).Distinct());
    }

    [Fact]
    public async Task An_unconfirmed_notice_is_still_reported_when_planning_fails_later_in_the_cycle()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        var other = Target with { Session = Guid.NewGuid().ToString("N") };
        var broken = false;
        await using var service = Supervised(() =>
        {
            var evidence = Unresponsive(Target, since);
            return evidence with { Health = [evidence.Health![0], new(other, evidence.Health[0].Observation! with { Identity = other })] };
        }, () => broken ? throw new IOException("fixture") : Acting, entry =>
        {
            if (entry.Outcome != "attempted") { broken = true; return false; }
            audit.Add(entry);
            return true;
        });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        log.Clear();
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Equal(1, Assert.Single(notices).Value);
        Assert.NotNull(due.Problem);
        Assert.Contains(log, line => line == "session reaper stale: planning incomplete; notices filed=0; unconfirmed=1");
    }

    [Fact]
    public async Task A_notice_whose_outcome_could_not_be_recorded_is_reported_unconfirmed_not_dry_run()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        await using var service = Supervised(() => Unresponsive(Target, since), () => Acting,
            entry => { if (entry.Outcome != "attempted") return false; audit.Add(entry); return true; });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        log.Clear();
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Equal(1, Assert.Single(notices).Value);
        Assert.Equal("notice unknown (audit-unavailable)", Assert.Single(due.Stale!, intent => intent.Operation == "notify-session").Reason);
        Assert.Contains(log, line => line == "session reaper stale: intents=2; notices filed=0; unconfirmed=1");
        Assert.DoesNotContain(log, line => line.StartsWith("session reaper stale dry-run", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("End")]
    [InlineData("Recover")]
    [InlineData("Probe")]
    public async Task The_supervisor_boundary_files_notices_only_and_refuses_every_other_action(string action)
    {
        var kind = Enum.Parse<SupervisorActionKind>(action);
        var boundary = new SupervisorNoticeBoundary(Notify);
        Assert.Equal(SupervisorActionOutcome.Refused, await boundary.ExecuteAsync(new(Guid.NewGuid(), Target, kind), default));
        Assert.Empty(notices);
        Assert.Equal(SupervisorActionOutcome.Requested,
            await boundary.ExecuteAsync(new(Guid.NewGuid(), Target, SupervisorActionKind.NotifySession), default));
        Assert.Equal(SupervisorActionOutcome.Requested,
            await boundary.ExecuteAsync(new(Guid.NewGuid(), Target, SupervisorActionKind.NotifyBacklog), default));
        Assert.NotEqual(SupervisorNoticeBoundary.Text, SupervisorNoticeBoundary.BacklogText);
    }

    SessionReaperEvidence Working(SessionHealthIdentity target)
    {
        var revision = ++healthRevision;
        var now = clock.GetUtcNow();
        return Evidence with { Snapshot = Evidence.Snapshot with { At = now,
                Sessions = [.. Evidence.Snapshot.Sessions.Select(row => row with { At = now })] },
            Health = [new(target, new(target, HealthRun, revision, revision, now, now.AddMinutes(1))
                { Complete = true, Working = true, Since = now })] };
    }
    DeliveryBacklog Queue(int depth, string? oldest = "message-a", TimeSpan? age = null, bool available = true, TimeSpan? observed = null)
    {
        var now = clock.GetUtcNow() - (observed ?? TimeSpan.Zero);
        return !available ? new(false, now, Reason: DeliveryBacklogReason.JournalUncertain)
            : depth == 0 ? new(true, now) : new(true, now, depth, 0, depth, 0, now - (age ?? TimeSpan.FromMinutes(1)),
                age ?? TimeSpan.FromMinutes(1), OldestId: oldest);
    }
    SessionReaperService Backlogged(SessionHealthIdentity target, Func<DeliveryBacklog> queue,
        Func<SessionReaperSettings>? config = null)
    {
        var service = Supervised(() => Working(target), config ?? (() => Acting));
        service.ReadBacklog = session => { Assert.Equal(target.Session, session); return queue(); };
        return service;
    }

    [Fact]
    public async Task An_overloaded_queue_files_one_notice_per_oldest_message_even_after_a_host_restart()
    {
        await using (var first = Backlogged(Target, () => Queue(16)))
        {
            await first.CycleAsync();
            clock.Advance(TimeSpan.FromMinutes(1));
            await first.CycleAsync();
            Assert.Contains(log, line => line == "session reaper backlog: notices filed=1");
        }
        await using (var second = Backlogged(Target with { HostRun = Guid.NewGuid() }, () => Queue(16)))
            await second.CycleAsync();
        Assert.Equal(2, Assert.Single(notices).Value);
        Assert.Equal(2, audit.Count(entry => entry is { Action: "supervisor.notify-backlog", Outcome: "requested" }));
    }

    [Fact]
    public async Task A_drained_queue_ends_the_episode_and_a_new_oldest_message_starts_another()
    {
        var queue = Queue(16);
        await using var service = Backlogged(Target, () => queue);
        await service.CycleAsync();
        queue = Queue(0);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.CycleAsync();
        queue = Queue(2, "message-b", TimeSpan.FromMinutes(31));
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.CycleAsync();
        Assert.Equal(2, notices.Count);
        Assert.All(notices.Values, count => Assert.Equal(1, count));
    }

    // #9773: a native session with no launch (or any row the policy rejects) is skipped; it neither aborts the scan nor fails the cycle.
    [Theory]
    [InlineData("unbound")]
    [InlineData("no-host-run")]
    public async Task A_row_the_backlog_policy_rejects_is_skipped_and_the_rest_are_still_noticed(string bad)
    {
        var other = Target with { Session = Guid.NewGuid().ToString("D") };
        other = bad == "unbound" ? other with { Launch = Guid.Empty } : other with { HostRun = Guid.Empty };
        var service = Supervised(() =>
        {
            var working = Working(Target);
            var fact = Assert.Single(working.Health!);
            return working with { Health = [fact with { Identity = other, Observation = fact.Observation! with { Identity = other } }, fact] };
        }, () => Acting);
        await using var _ = service;
        var reads = new List<string>();
        service.ReadBacklog = session => { reads.Add(session); return Queue(16); };
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(result.Problem);
        Assert.Equal(1, Assert.Single(notices).Value);
        Assert.Contains(log, line => line == "session reaper backlog: notices filed=1");
        // An unbound session cannot be named by the notice, so its backlog is not even read.
        string[] expected = bad == "unbound" ? [Target.Session] : [other.Session, Target.Session];
        Assert.Equal(expected, reads);
    }

    [Theory]
    [InlineData("stale-off")]
    [InlineData("actions-off")]
    [InlineData("unavailable")]
    [InlineData("old-evidence")]
    [InlineData("backing-up")]
    [InlineData("no-oldest")]
    [InlineData("no-hook")]
    public async Task No_backlog_notice_without_both_switches_and_current_overloaded_evidence(string missing)
    {
        var queue = missing switch
        {
            "unavailable" => Queue(16, available: false),
            "old-evidence" => Queue(16, observed: TimeSpan.FromMinutes(2)),
            "backing-up" => Queue(6, age: TimeSpan.FromMinutes(11)),
            "no-oldest" => Queue(16, oldest: null),
            _ => Queue(16),
        };
        await using var service = Backlogged(Target, () => queue, missing switch
        {
            "stale-off" => () => Acting with { StalePolicy = false },
            "actions-off" => () => Acting with { SupervisorActions = false },
            _ => () => Acting,
        });
        var reads = 0;
        var read = service.ReadBacklog!;
        service.ReadBacklog = missing == "no-hook" ? null : session => { reads++; return read(session); };
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.CycleAsync();
        Assert.Empty(notices);
        Assert.Empty(audit);
        // Either switch off means the backlog is never read, not merely that the adapter refuses.
        if (missing is "stale-off" or "actions-off") Assert.Equal(0, reads);
    }

    async Task<SessionReaperReceipt> Cycle(bool stale, Func<SessionReaperEvidence>? evidence = null)
    {
        await using var service = Service(_ => Task.FromResult((evidence ?? Unresponsive)()),
            () => Settings with { StalePolicy = stale });
        return Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
    }

    [Fact]
    public async Task Stale_planning_is_off_by_default_and_leaves_the_receipt_unchanged()
    {
        Assert.False(Settings.StalePolicy);
        await using var service = Service(_ => Task.FromResult(Unresponsive()));
        var first = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        clock.Advance(TimeSpan.FromMinutes(20));
        var second = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.All(new[] { first, second }, receipt => { Assert.Null(receipt.Stale); Assert.Null(receipt.StaleProblem); Assert.Null(receipt.Health); });
        foreach (var file in Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            Assert.False(json.RootElement.TryGetProperty("stale", out _));
            Assert.False(json.RootElement.TryGetProperty("staleProblem", out _));
            Assert.False(json.RootElement.TryGetProperty("health", out _));
        }
        Assert.DoesNotContain(log, line => line.Contains("stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enabled_stale_planning_records_the_shared_planners_aged_intents_and_ends_nothing()
    {
        await using var service = Service(_ => Task.FromResult(Unresponsive()), () => Settings with { StalePolicy = true });
        var first = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(first.Stale!);
        clock.Advance(TimeSpan.FromMinutes(15));
        var due = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(due.StaleProblem);
        Assert.Equal(["stale-mark", "notify-session"], due.Stale!.Select(intent => intent.Operation));
        Assert.All(due.Stale!, intent =>
        {
            Assert.Equal(Target.Session, intent.Session);
            Assert.Equal("Unresponsive", intent.State);
            Assert.Equal(2, intent.Revision);
            Assert.StartsWith("dry-run:", intent.Reason, StringComparison.Ordinal);
        });
        Assert.Empty(due.Ended);
        Assert.Equal("dry-run: eligible", Assert.Single(due.Kept).Reason);
        Assert.Contains(log, line => line == "session reaper stale dry-run: intents=2; no effects");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "reaper", "receipts", due.Id + ".json")));
        Assert.Equal(2, json.RootElement.GetProperty("stale").GetArrayLength());
    }

    [Fact]
    public async Task Health_visibility_records_state_age_and_next_action_but_clears_age_after_missing_evidence()
    {
        var available = true;
        await using var service = Service(_ => Task.FromResult(available ? Unresponsive() : Unresponsive() with { Health = null }),
            () => Settings with { StalePolicy = true });
        var first = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        var initial = Assert.Single(first.Health!);
        Assert.Equal("Unresponsive", initial.State);
        Assert.Equal("Current", initial.Evidence);
        Assert.Equal(0, initial.SecondsInState);
        clock.Advance(TimeSpan.FromMinutes(1));
        var aged = Assert.Single((await service.CycleAsync())!.Health!);
        Assert.Equal(60, aged.SecondsInState);
        Assert.Equal(initial.Since, aged.Since);
        available = false;
        var missing = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(missing.Health!);
        available = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        var recovered = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Equal(0, Assert.Single(recovered.Health!).SecondsInState);
        Assert.Empty(recovered.Ended);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "reaper", "receipts", recovered.Id + ".json")));
        Assert.Equal("none", json.RootElement.GetProperty("health")[0].GetProperty("nextAction").GetString());
    }

    [Fact]
    public async Task Stale_health_is_reduced_once_per_cycle_in_one_shared_evidence_snapshot()
    {
        var enabled = true;
        var fail = false;
        await using var service = Service(_ => fail ? throw new IOException("fixture") : Task.FromResult(Unresponsive()),
            () => Settings with { StalePolicy = enabled });
        Assert.Equal(0, service.HealthSnapshot.Tick);
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());

        var snapshot = service.HealthSnapshot;
        Assert.Equal(2, snapshot.Tick);
        var (identity, state) = Assert.Single(snapshot.Sessions);
        Assert.Equal(Target, identity);
        Assert.Equal(SessionHealthEvidence.Current, state.Evidence);
        Assert.Equal(SessionHealthKind.Unresponsive, state.Kind);
        Assert.Equal(Assert.Single(receipt.Health!).SecondsInState, state.Age!.Value.TotalSeconds);
        fail = true;
        await service.CycleAsync();
        Assert.Equal(2, service.HealthSnapshot.Tick);
        Assert.Equal(SessionHealthEvidence.Unknown, Assert.Single(service.HealthSnapshot.Sessions).Value.Evidence);
        (fail, enabled) = (false, false);
        await service.CycleAsync();
        Assert.Equal(2, service.HealthSnapshot.Tick);
        Assert.Null(Assert.Single(service.HealthSnapshot.Sessions).Value.Age);
    }

    [Fact]
    public async Task Enabled_stale_planning_without_verified_health_evidence_records_a_problem_and_no_intents()
    {
        var result = await Cycle(stale: true, () => Evidence with { Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow() } });
        Assert.Empty(result.Stale!);
        Assert.Equal("health evidence unavailable; no stale intents", result.StaleProblem);
        Assert.Null(result.Problem);
        Assert.Empty(result.Ended);
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    public async Task Equivalent_session_guids_reject_ambiguous_evidence_and_forget_its_age(string format)
    {
        var duplicate = false;
        var first = Target with { Session = Guid.Parse(Target.Session).ToString("D") };
        var second = Target with { Session = Guid.Parse(Target.Session).ToString(format).ToUpperInvariant() };
        await using var service = Service(_ =>
        {
            var evidence = Unresponsive();
            var observation = evidence.Health![0].Observation! with { Identity = first };
            return Task.FromResult(evidence with { Health = duplicate
                ? [new(first, observation), new(second, observation with { Identity = second })]
                : [new(first, observation)] });
        }, () => Settings with { StalePolicy = true });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        duplicate = true;
        var rejected = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(rejected.Stale!);
        Assert.Equal("health evidence unavailable; no stale intents", rejected.StaleProblem);
        Assert.Null(rejected.Problem);
        Assert.Empty(rejected.Ended);
        duplicate = false;
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Empty(Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Stale!);
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Stale!.Count);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("incomplete")]
    [InlineData("expired")]
    [InlineData("held")]
    [InlineData("gap")]
    [InlineData("revision")]
    public async Task Rejected_health_is_receipted_without_losing_valid_sessions_proposals(string problem)
    {
        var reject = false;
        var other = Target with { Session = Guid.NewGuid().ToString("N"), Profile = "private fixture detail" };
        await using var service = Service(_ =>
        {
            var evidence = Unresponsive();
            var observation = evidence.Health![0].Observation! with { Identity = other };
            SessionHealthObservation? invalid = !reject ? observation : problem switch
            {
                "null" => null,
                "incomplete" => observation with { Complete = false },
                "expired" => observation with { At = clock.GetUtcNow().AddMinutes(-2),
                    ValidUntil = clock.GetUtcNow().AddMinutes(-1) },
                "held" => observation with { Held = true },
                "gap" => observation with { Gap = true },
                _ => observation with { CompletedRevision = -1 },
            };
            return Task.FromResult(evidence with { Health = [evidence.Health[0], new(other, invalid)] });
        }, () => Settings with { StalePolicy = true });
        var first = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(first.Stale!);
        Assert.Null(first.StaleProblem);
        clock.Advance(TimeSpan.FromMinutes(15));
        reject = true;
        var partial = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(partial.StaleProblem);
        Assert.DoesNotContain("private fixture detail", partial.StaleProblem);
        Assert.Equal(2, partial.Stale!.Count);
        Assert.All(partial.Stale!, intent => Assert.Equal(Target.Session, intent.Session));
        Assert.Null(partial.Problem);
        Assert.Empty(partial.Ended);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "reaper", "receipts", partial.Id + ".json")));
        Assert.Equal(partial.StaleProblem, json.RootElement.GetProperty("staleProblem").GetString());
        reject = false;
        clock.Advance(TimeSpan.FromMinutes(15));
        var resumed = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(resumed.StaleProblem);
        Assert.Equal(2, resumed.Stale!.Count);
        Assert.All(resumed.Stale!, intent => Assert.Equal(Target.Session, intent.Session));
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(4, Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Stale!.Count);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("unavailable")]
    [InlineData("invalid")]
    [InlineData("unwritten")]
    public async Task Disabling_stale_planning_or_losing_evidence_forgets_the_prior_state_age(string interruption)
    {
        var enabled = true;
        var fail = false;
        var invalid = false;
        await using var service = Service(_ => fail ? throw new IOException("fixture")
                : Task.FromResult(invalid ? Unresponsive() with { Health = [new(Target, null)] } : Unresponsive()),
            () => Settings with { StalePolicy = enabled });
        await service.CycleAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        (enabled, fail, invalid) = (interruption != "disabled", interruption == "unavailable", interruption == "invalid");
        var receipts = Path.Combine(folder, "reaper", "receipts");
        if (interruption == "unwritten")
        {
            Directory.Delete(receipts, recursive: true);
            File.WriteAllText(receipts, "blocked");
            await Assert.ThrowsAnyAsync<IOException>(() => service.CycleAsync());
            File.Delete(receipts);
        }
        else
        {
            var interrupted = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.True(interrupted.Stale is null or []);
        }
        (enabled, fail, invalid) = (true, false, false);
        clock.Advance(TimeSpan.FromMinutes(15));
        var resumed = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Empty(resumed.Stale!);
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Stale!.Count);
    }
}
