using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Reaping;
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

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Enabled_host_adapter_records_only_nonending_complete_stale_evidence(bool ending, bool complete)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"reaper":{"stalePolicy":true}}""");
        await using var source = new Source
        {
            CompleteTranscript = complete,
            Ending = ending,
            Bound = new(42, DateTimeOffset.UtcNow.AddHours(-1))
        };
        source.Current = source.Current with
        {
            Attention = new()
            {
                Kind = AttentionKind.Error,
                Since = DateTimeOffset.UtcNow.AddMinutes(-3)
            }
        };
        await using var service = SessionReaperHost.Create(folder, "fixture-vm", source, log.Add);
        var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(receipt.Problem);
        Assert.Null(receipt.StaleProblem);
        Assert.Equal(0, receipt.StaleRevision);
        var count = !ending && complete ? 3 : 0;
        Assert.Equal(count, receipt.Stale!.Count);
        Assert.All(receipt.Stale, i => Assert.Equal(source.Bound, i.Process));
        Assert.Empty(receipt.Ended);
        Assert.False(Assert.Single(receipt.Kept).Eligible);
        Assert.Equal(1, source.Reads);
        Assert.Contains(log, line => line.Contains($"session stale policy dry-run: intents={count}; no effects"));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(count, json.RootElement.GetProperty("stale").GetArrayLength());
        if (count > 0)
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("stale")[2].GetProperty("targetSession").ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Default_off_preserves_reaper_receipts_and_unavailable_stale_evidence_is_explicit(bool enabled)
    {
        await using var service = Service(config: () => Settings with { StalePolicy = enabled });
        var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Null(receipt.Problem);
        Assert.Null(receipt.Stale);
        Assert.Equal(enabled, receipt.StaleProblem is not null);
        Assert.Equal("dry-run: eligible", Assert.Single(receipt.Kept).Reason);
        Assert.Empty(receipt.Ended);
        if (!enabled)
        {
            var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            Assert.False(json.RootElement.TryGetProperty("stale", out _));
            Assert.False(json.RootElement.TryGetProperty("staleProblem", out _));
            Assert.False(json.RootElement.TryGetProperty("staleRevision", out _));
            Assert.DoesNotContain(log, line => line.Contains("session stale policy"));
        }
    }

    [Fact]
    public async Task Disabling_or_losing_discovery_resets_the_stale_observation_episode()
    {
        var config = Settings with { StalePolicy = true };
        var incomplete = false;
        var process = new SessionProcess(42, clock.GetUtcNow().AddDays(-1));
        var session = new Session
        {
            Id = "fixture-session",
            Agent = AgentKind.Copilot,
            Status = SessionStatus.Working,
            StatusSince = clock.GetUtcNow(),
            UpdatedAt = clock.GetUtcNow(),
            Activity = new(),
            Attention = new() { Kind = AttentionKind.NotResponding, Since = clock.GetUtcNow() }
        };
        await using var service = Service(_ => Task.FromResult(Evidence with
        {
            Snapshot = Evidence.Snapshot with { At = clock.GetUtcNow(), Complete = !incomplete },
            StaleSessions = [new(session, process)],
            Revision = 7,
        }), () => config);
        Assert.Empty((await service.CycleAsync())!.Stale!);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(3, (await service.CycleAsync())!.Stale!.Count);
        config = config with { StalePolicy = false };
        Assert.Null((await service.CycleAsync())!.Stale);
        config = config with { StalePolicy = true };
        Assert.Empty((await service.CycleAsync())!.Stale!);
        incomplete = true;
        Assert.NotNull((await service.CycleAsync())!.Problem);
        incomplete = false;
        Assert.Empty((await service.CycleAsync())!.Stale!);
    }

    [Theory]
    [InlineData("""{}""", false, false)]
    [InlineData("""{"reaper":{"stalePolicy":true}}""", true, false)]
    [InlineData("""{"reaper":{"stalePolicy":false}}""", false, false)]
    [InlineData("""{"reaper":{"stalePolicy":"true"}}""", false, true)]
    [InlineData("""{"reaper":{"stalePolicy":true,"stalePolicy":false}}""", false, true)]
    public void Stale_config_is_default_off_and_rejects_invalid_or_ambiguous_values(string text, bool enabled, bool invalid)
    {
        var (settings, problem) = HostSettings.Parse(text, "fixture");
        Assert.Equal(enabled, settings.Reaper.StalePolicy);
        Assert.Equal(invalid, problem is not null);
    }

    sealed class Source : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session Current { get; set; } = new()
        {
            Id = SessionReaperPolicyTests.Builder().Id,
            Title = "SG Builder",
            Agent = AgentKind.Copilot,
            Status = SessionStatus.Idle,
            StatusSince = DateTimeOffset.UtcNow.AddHours(-2),
            UpdatedAt = DateTimeOffset.UtcNow,
            Activity = new(),
        };
        public SessionProcess? Bound { get; init; }
        public bool CompleteTranscript { get; init; }
        public bool Ending { get; init; }
        public int Reads { get; private set; }
        public IReadOnlyList<Session> Snapshot() => [Ending ? Current with { Status = SessionStatus.Ending } : Current];
        public long? StopSafetyGeneration => 0;
        public SessionStopSafetySnapshot? CaptureStopSafety()
        {
            Reads++;
            return new(0, null, [new(Current, Bound, CompleteTranscript, CompleteTranscript)]);
        }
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
    public async Task Host_lifetime_starts_once_ticks_at_fifteen_minutes_and_cancels_pending_reads()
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
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(receipts.Reader.TryRead(out _));
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Discovery_failure_is_receipted_and_the_next_scheduled_cycle_recovers()
    {
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        var calls = 0;
        await using var service = Service(_ => Interlocked.Increment(ref calls) == 1
            ? throw new System.ComponentModel.Win32Exception("private fixture detail")
            : Task.FromResult(Evidence with
            {
                Snapshot = Evidence.Snapshot with
                {
                    At = clock.GetUtcNow(),
                    Sessions = [SessionReaperPolicyTests.Builder() with { At = clock.GetUtcNow() }]
                }
            }));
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
}
