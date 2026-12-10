using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UpdateReporterTests
{
    [Theory]
    [InlineData("closed")]
    [InlineData("send")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    [InlineData("disconnected")]
    public async Task A_failed_report_retries_without_another_state_change_and_only_acknowledgement_ends_retry(string fault)
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel();
        await using var host = await Connect(channel, time);
        var logs = new ConcurrentQueue<string>();
        channel.Failure = fault;
        using var reporter = new UpdateReporter(host, null, logs.Enqueue);
        await reporter.ReportAsync();
        var before = channel.Attempts;
        Assert.NotEmpty(logs);

        time.Advance(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => channel.Attempts > before, "the failed report retried");
        Assert.Equal(before + 1, channel.Attempts);
        Assert.Empty(channel.Accepted);

        channel.Failure = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => channel.Accepted.Count == 1, "the report acknowledged");
        await reporter.ReportAsync();
        var accepted = channel.Attempts;
        time.Advance(TimeSpan.FromMinutes(1));
        await reporter.ReportAsync();
        Assert.Equal(accepted, channel.Attempts);
        Assert.Single(logs);
        Assert.False(Assert.Single(channel.Accepted).State.Installer);
    }

    [Fact]
    public async Task Disposing_a_reporter_cancels_pending_retries()
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel { Failure = "send" };
        await using var host = await Connect(channel, time);
        var reporter = new UpdateReporter(host, null, _ => { });
        await reporter.ReportAsync();
        reporter.Dispose();
        var before = channel.Attempts;

        time.Advance(TimeSpan.FromMinutes(1));
        await reporter.ReportAsync();

        Assert.Equal(before, channel.Attempts);
    }

    [Fact]
    public async Task Disposing_a_reporter_cancels_an_in_flight_report_without_retrying_or_acknowledging_it()
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel { HoldReports = true };
        await using var host = await Connect(channel, time);
        var logs = new ConcurrentQueue<string>();
        using var reporter = new UpdateReporter(host, null, logs.Enqueue);
        await channel.ReportStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = reporter.ReportAsync();
        Assert.False(queued.IsCompleted);

        reporter.Dispose();

        await channel.ReportCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await queued.WaitAsync(TimeSpan.FromSeconds(5));
        var before = channel.Attempts;
        time.Advance(TimeSpan.FromMinutes(1));
        await reporter.ReportAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(before, channel.Attempts);
        Assert.Empty(channel.Accepted);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task An_explicit_host_refusal_does_not_start_a_transport_retry()
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel { Failure = "refused" };
        await using var host = await Connect(channel, time);
        using var reporter = new UpdateReporter(host, null, _ => { });
        await reporter.ReportAsync();
        var before = channel.Attempts;

        time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(before, channel.Attempts);
    }

    [Fact]
    public async Task Recovery_reports_the_current_phase_and_persisted_failure_not_the_failed_sends_old_snapshot()
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel { Failure = "send" };
        await using var host = await Connect(channel, time);
        var source = new PendingCheck();
        var observed = new ObservedUpdater(source, time);
        var prefs = new AppPreferences();
        var manager = new HostManager(new InstallLayout("unused", "unused", "test"), new FakeTasks(), new FakeProcesses(),
            _ => throw new InvalidOperationException("no host management"), userId: "test", userSid: "test");
        var auto = new AutoUpdater(observed, host, manager, () => prefs, p => prefs = p, _ => { },
            _ => throw new InvalidOperationException("no installation"), time);
        using var reporter = new UpdateReporter(host, auto, _ => { });
        await reporter.ReportAsync();
        var checking = observed.CheckAsync();
        await reporter.ReportAsync();
        prefs = prefs with { LastUpdate = new UpdateResult { Outcome = UpdateOutcome.Failed, At = Make.T0, Code = "apply-failed" } };
        channel.Failure = null;

        time.Advance(TimeSpan.FromSeconds(5));
        await Wait.UntilAsync(() => !channel.Accepted.IsEmpty, "the current state replayed");

        var report = Assert.Single(channel.Accepted);
        Assert.Equal(UpdatePhase.Checking, report.State.Phase);
        Assert.Equal(UpdateOutcome.Failed, report.State.Last?.Outcome);
        Assert.Equal("apply-failed", report.State.Last?.Code);
        source.Answer.SetResult(null);
        await checking;
    }

    sealed class PendingCheck : IUpdater
    {
        public readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? InstalledVersion => "0.1.0";
        public string? Ready => null;
        public Task<string?> CheckAsync() => Answer.Task;
        public Task DownloadAsync(Action<int> progress) => throw new InvalidOperationException("no download");
        public void ApplyAndRestart(string version, Action? handedOver = null) => throw new InvalidOperationException("no install");
    }

    [Fact]
    public async Task An_ambiguous_send_invalidates_the_old_acknowledgement_even_when_state_reverts()
    {
        var time = new FakeTimeProvider(Make.T0);
        await using var channel = new ReportChannel();
        await using var host = await Connect(channel, time);
        var prefs = new AppPreferences();
        var manager = new HostManager(new InstallLayout("unused", "unused", "test"), new FakeTasks(), new FakeProcesses(),
            _ => throw new InvalidOperationException("no host management"), userId: "test", userSid: "test");
        var auto = new AutoUpdater(new PendingCheck(), host, manager, () => prefs, p => prefs = p,
            _ => { }, _ => throw new InvalidOperationException("no installation"), time);
        using var reporter = new UpdateReporter(host, auto, _ => { });
        await reporter.ReportAsync();
        Assert.Single(channel.Accepted);
        channel.Failure = "timeout";
        channel.ApplyBeforeFailure = true;
        prefs = prefs with { LastUpdate = new UpdateResult { Outcome = UpdateOutcome.Failed, At = Make.T0 } };
        await reporter.ReportAsync();
        Assert.Equal(UpdateOutcome.Failed, channel.Accepted.Last().State.Last?.Outcome);
        prefs = prefs with { LastUpdate = null };
        channel.Failure = null;

        time.Advance(TimeSpan.FromSeconds(5));

        Assert.Equal(3, channel.Accepted.Count);
        Assert.Null(channel.Accepted.Last().State.Last);
    }

    static async Task<HostConnection> Connect(ReportChannel channel, FakeTimeProvider time)
    {
        var host = new HostConnection(_ => Task.FromResult<IClientChannel>(channel), InlineDispatcher.Instance)
        {
            Time = time,
            Subscribes = false,
        };
        host.Start();
        await host.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return host;
    }

    internal sealed class ReportChannel : IClientChannel
    {
        public HostStatus Status = FakeHost.StatusOf();
        public string? RecoveryCode;
        public int RecoveryChecks;
        readonly Channel<ChannelEvent> events = Channel.CreateUnbounded<ChannelEvent>();
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<JsonElement> pendingReport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts;
        public string? Failure;
        public bool ApplyBeforeFailure;
        public bool HoldReports;
        public TaskCompletionSource ReportStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReportCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts => Volatile.Read(ref attempts);
        public ConcurrentQueue<UpdateReport> Accepted { get; } = new();
        public string PeerId => "local-test";
        public string PeerName => "Test app";
        public string PeerKind => "windows";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => events.Reader;

        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            object result;
            if (op == Ops.Hello)
            {
                result = new HelloResult(1, new MachineInfo("host-id", "Test PC", "windows", "0.1.0"), [HostOps.Capability]);
            }
            else if (op is HostOps.Subscribe or HostOps.Status) { result = Status; }
            else if (op == HostOps.ProbeHold) { result = new ProbeHoldResult(false); }
            else if (op == HostOps.UpdateRecovery) { RecoveryChecks++; if (Status.UpdateRecoveryEligible is null) { throw new HostErrorException($"unknown op {op}"); } result = new UpdateRecoveryResult(RecoveryCode is null, RecoveryCode); }
            else if (op == HostOps.UpdateReport)
            {
                Interlocked.Increment(ref attempts);
                if (HoldReports) { return HoldReportAsync(ct); }
                if (ApplyBeforeFailure) { Accepted.Enqueue((UpdateReport)data!); }
                if (Failure is { } fault)
                {
                    throw fault switch
                    {
                        "closed" => new ObjectDisposedException("pipe"),
                        "send" => new IOException("send failed"),
                        "timeout" => new TimeoutException("report timed out"),
                        "cancelled" => new OperationCanceledException("report cancelled"),
                        "refused" => new HostErrorException("refused by host"),
                        _ => new HostNotRunningException("not connected"),
                    };
                }
                if (!ApplyBeforeFailure) { Accepted.Enqueue((UpdateReport)data!); }
                result = new { ok = true };
            }
            else { throw new InvalidOperationException(op); }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options));
        }

        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            (await RequestAsync(op, data, timeout, ct, progress), -1);
        async Task<JsonElement> HoldReportAsync(CancellationToken ct)
        {
            ReportStarted.TrySetResult();
            try { return await pendingReport.Task.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ReportCancelled.TrySetResult();
                throw;
            }
        }
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync()
        {
            events.Writer.TryComplete();
            pendingReport.TrySetCanceled();
            closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
