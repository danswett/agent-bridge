using System.Text.Json;
using System.Threading.Channels;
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
    SessionReaperService Service(Func<CancellationToken, Task<ReaperSnapshot>> read) =>
        new(folder, "fixture-vm", read, () => Settings, log.Add, clock);
    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } return Task.CompletedTask; }
    static Task<ReaperSnapshot> Read(CancellationToken _) =>
        Task.FromResult(SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()));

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

    sealed class Source : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => [new()
        {
            Id = SessionReaperPolicyTests.Builder().Id, Title = "SG Builder", Agent = AgentKind.Copilot,
            Status = SessionStatus.Idle, StatusSince = DateTimeOffset.UtcNow.AddHours(-2),
            UpdatedAt = DateTimeOffset.UtcNow, Activity = new(),
        }];
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public Session? Get(string id) => throw new NotSupportedException();
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Live_requested_still_keeps_every_session_and_atomically_persists_a_dry_run()
    {
        await using var service = Service(Read);
        var result = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.Equal("dry-run", result.Mode);
        Assert.Empty(result.Ended);
        Assert.False(Assert.Single(result.Kept).Eligible);
        Assert.Contains("stop intents unreadable", Assert.Single(result.Kept).Reason);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "reaper", "receipts"), "*.json"));
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(result.Id, json.RootElement.GetProperty("id").GetString());
        Assert.Equal(result.Machine, json.RootElement.GetProperty("machine").GetString());
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
        Assert.NotEmpty(log);
    }

    [Fact]
    public async Task Timer_starts_once_ticks_at_fifteen_minutes_and_stops_with_host_lifetime()
    {
        var calls = 0;
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        await using var service = Service(ct => { Interlocked.Increment(ref calls); return Read(ct); });
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        service.Start(); service.Start();
        await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, calls);
        await service.DisposeAsync();
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Timed_out_read_blocks_overlap_and_late_evidence_is_never_published()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ReaperSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var service = Service(_ => { Interlocked.Increment(ref calls); entered.TrySetResult(); return release.Task; });
        var first = service.CycleAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(await service.CycleAsync());
            clock.Advance(TimeSpan.FromMinutes(2));
            var failed = Assert.IsType<SessionReaperReceipt>(await first.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.NotNull(failed.Problem);
            Assert.Empty(failed.Ended);
            Assert.Empty(failed.Kept);
            Assert.NotNull(Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Problem);
            Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(await Read(default)); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Blocking_config_or_snapshot_cannot_hold_deadline_or_shutdown(bool blockConfig, bool deadline)
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        void Block()
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(Thread.CurrentThread);
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
        }
        await using var service = new SessionReaperService(folder, "fixture-vm",
            ct => { if (!blockConfig) { Block(); } return Read(ct); },
            () => { if (blockConfig) { Block(); } return Settings; }, log.Add, clock);
        var receipts = Channel.CreateUnbounded<SessionReaperReceipt>();
        service.Completed += receipt => receipts.Writer.TryWrite(receipt);
        Task<SessionReaperReceipt?>? cycle = null;
        if (deadline) { cycle = service.CycleAsync(); } else { service.Start(); }
        try
        {
            var reader = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(reader.IsThreadPoolThread);
            Assert.True(reader.IsBackground);
            if (deadline)
            {
                clock.Advance(TimeSpan.FromMinutes(2));
                Assert.NotNull(Assert.IsType<SessionReaperReceipt>(await cycle!.WaitAsync(TimeSpan.FromSeconds(10))).Problem);
                Assert.NotNull(Assert.IsType<SessionReaperReceipt>(await service.CycleAsync()).Problem);
                Assert.Equal(1, calls);
            }
            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var failed = await receipts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(failed.Problem);
            Assert.Empty(failed.Ended);
            Assert.Empty(failed.Kept);
        }
        finally
        {
            release.Set();
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (cycle is not null) { await cycle.WaitAsync(TimeSpan.FromSeconds(10)); }
        }
    }

    [Fact]
    public async Task Evidence_returned_after_deadline_is_never_planned()
    {
        await using var service = Service(ct =>
        {
            clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(1));
            return Read(ct);
        });
        var failed = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(failed.Problem);
        Assert.Empty(failed.Kept);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unavailable_or_wrong_machine_evidence_is_not_empty_success(bool unavailable)
    {
        await using var service = Service(async ct => unavailable ? throw new IOException("fixture-private")
            : (await Read(ct)) with { Machine = "other" });
        var failed = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
        Assert.NotNull(failed.Problem);
        Assert.DoesNotContain("fixture-private", failed.Problem);
        Assert.Empty(failed.Ended);
        Assert.Empty(failed.Kept);
        Assert.NotEmpty(log);
    }

    [Fact]
    public async Task Non_io_receipt_failure_is_logged_and_does_not_break_later_ticks_or_shutdown()
    {
        var failures = Channel.CreateUnbounded<string>();
        await using var service = new SessionReaperService(folder + "\0", "fixture-vm", Read, () => Settings,
            line => { if (line.Contains("cycle unavailable")) { failures.Writer.TryWrite(line); } }, clock);
        service.Start();
        await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMinutes(15));
        await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Receipt_write_failure_is_reported_instead_of_claiming_a_completed_cycle()
    {
        Directory.CreateDirectory(folder);
        var root = Path.Combine(folder, "not-a-directory");
        File.WriteAllText(root, "");
        await using var service = new SessionReaperService(root, "fixture-vm", Read, () => Settings, log.Add, clock);
        var completed = false;
        service.Completed += _ => completed = true;
        await Assert.ThrowsAnyAsync<IOException>(() => service.CycleAsync());
        Assert.False(completed);
        Assert.Contains(log, line => line.Contains("receipt unavailable"));
    }
}
