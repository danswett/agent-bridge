using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// One publisher for the host's lifetime; each connection owns and awaits its loop.
public sealed class FleetPublication
{
    readonly ISessionSource source;
    readonly bool share;
    readonly TimeProvider clock;
    readonly FleetPublisher publisher;
    readonly Action<string>? log;
    long? failedAt;
    TimeSpan retry;
    FleetPublicationStatus status = new("not-started");
    public event Action? Changed;
    event Action? metadataCommitted;
    public void MetadataCommitted() => metadataCommitted?.Invoke();

    public FleetPublication(ISessionSource source, string machine, bool share, Func<string, string?>? name = null,
        TimeProvider? time = null, Action<string>? log = null, Func<JsonElement, JsonElement>? sign = null,
        Func<string, SessionProcess?, string?>? sessionRole = null, Func<FleetLaunchOffer>? launchOffers = null,
        Func<string, SessionProcess?, string?>? displayRole = null, Func<DateTimeOffset, MachineHealth>? health = null,
        Func<string, SessionProcess?, RosterScreenProof?>? screen = null, FleetActivations? activations = null, DurableSessionErrors? errors = null,
        Func<string, SessionProcess?, string?>? cliVersion = null, Func<string, (DateTimeOffset Since, int Held, int Urgent)?>? turnHold = null,
        Func<string, SessionProcess?, string?>? replaces = null, Func<(IReadOnlyDictionary<string, RosterStopIntentValue?> Rows, DateTimeOffset At)?>? stopIntents = null, Func<string, SessionProcess?, string?>? doorbell = null,
        Func<string, SessionProcess, string, bool>? activated = null, Func<string, ContextWindowUse?>? contextUse = null,
        Func<string, SessionProcess?, AgentBridge.Host.Delivery.Launch.LaunchOrigin?>? launchOrigin = null, Func<bool>? shareMetadata = null,
        Func<string, AssignmentRecord?>? assignmentOf = null, Func<string, SessionProcess?, AgentBridge.Host.Delivery.Launch.LaunchLifecycle?>? recordedLifecycle = null,
        Func<FleetLifecyclePolicy?>? lifecyclePolicy = null)
    {
        this.source = source; this.share = share; this.log = log;
        clock = time ?? TimeProvider.System;
        publisher = new FleetPublisher(source, machine, name, clock, sign, sessionRole, launchOffers, log, displayRole, health, screen, activations, errors, cliVersion, turnHold, replaces, stopIntents, doorbell, activated, contextUse, launchOrigin, shareMetadata, assignmentOf,
            recordedLifecycle, lifecyclePolicy);
    }

    public FleetPublicationStatus Status => Volatile.Read(ref status);

    // RosterStats: the delay from a change to the put that published it. removalSeen: when the first removal not yet looked at came.
    internal Action<TimeSpan>? Published { get; set; }
    long removalSeen;

    public async Task<bool> PollAsync(Func<JsonElement, CancellationToken, Task> put, bool force = false, CancellationToken ct = default,
        bool relaySupportsSessionId = false, bool relaySupportsEvidence = false, bool relaySupportsSessionRole = false, bool relaySupportsLaunchOffers = false, bool relaySupportsDisplayRole = false,
        bool relaySupportsHealth = false, int relayRecordMaxBytes = RegistryStreamProtocol.LegacyMaxRecordBytes, bool relaySupportsLaneErrors = false, bool relaySupportsFieldObservedAt = false,
        bool relaySupportsLaneDelivery = false, bool relaySupportsAwaitingAnswer = false, bool relaySupportsModelContext = false, bool relaySupportsDevBoxKeepAwake = false, bool relaySupportsScreenProof = false, bool relaySupportsSessionHealth = false, bool relaySupportsPages = false, bool relaySupportsFieldObservedAtV2 = false, bool relaySupportsDurableErrors = false, bool relaySupportsShards = false, bool relaySupportsWait = false, bool relaySupportsLaunchSeatRoles = false, bool relaySupportsExecutionIdentity = false, bool relaySupportsLaneHold = false, bool relaySupportsLastTool = false, bool relaySupportsTurn = false, bool relaySupportsTurnHold = false, bool relaySupportsHostBuild = false, bool relaySupportsHostState = false, bool relaySupportsLoadBand = false, bool relaySupportsRosterStats = false, bool relaySupportsReplaces = false, bool relaySupportsStopIntent = false, bool relaySupportsActivityTimes = false, bool relaySupportsDoorbell = false, bool relaySupportsMetadataLaunch = false, bool relaySupportsMetadataAssignment = false,
        bool relaySupportsMetadataLifecycle = false)
    {
        ct.ThrowIfCancellationRequested();
        if (failedAt is { } at && clock.GetElapsedTime(at) < retry) { return false; }
        try
        {
            var sent = await publisher.PublishAsync(put, share: share, force: force, ct: ct, relaySupportsSessionId: relaySupportsSessionId,
                relaySupportsEvidence: relaySupportsEvidence, relaySupportsSessionRole: relaySupportsSessionRole, relaySupportsLaunchOffers: relaySupportsLaunchOffers, relaySupportsDisplayRole: relaySupportsDisplayRole,
                relaySupportsHealth: relaySupportsHealth, relayRecordMaxBytes: relayRecordMaxBytes, relaySupportsLaneErrors: relaySupportsLaneErrors, relaySupportsFieldObservedAt: relaySupportsFieldObservedAt,
                relaySupportsLaneDelivery: relaySupportsLaneDelivery, relaySupportsAwaitingAnswer: relaySupportsAwaitingAnswer, relaySupportsModelContext: relaySupportsModelContext, relaySupportsDevBoxKeepAwake: relaySupportsDevBoxKeepAwake, relaySupportsScreenProof: relaySupportsScreenProof, relaySupportsSessionHealth: relaySupportsSessionHealth, relaySupportsPages: relaySupportsPages, relaySupportsFieldObservedAtV2: relaySupportsFieldObservedAtV2, relaySupportsDurableErrors: relaySupportsDurableErrors, relaySupportsShards: relaySupportsShards, relaySupportsWait: relaySupportsWait, relaySupportsLaunchSeatRoles: relaySupportsLaunchSeatRoles, relaySupportsExecutionIdentity: relaySupportsExecutionIdentity, relaySupportsLaneHold: relaySupportsLaneHold, relaySupportsLastTool: relaySupportsLastTool, relaySupportsTurn: relaySupportsTurn, relaySupportsTurnHold: relaySupportsTurnHold, relaySupportsHostBuild: relaySupportsHostBuild, relaySupportsHostState: relaySupportsHostState, relaySupportsLoadBand: relaySupportsLoadBand, relaySupportsRosterStats: relaySupportsRosterStats, relaySupportsReplaces: relaySupportsReplaces, relaySupportsStopIntent: relaySupportsStopIntent, relaySupportsActivityTimes: relaySupportsActivityTimes, relaySupportsDoorbell: relaySupportsDoorbell, relaySupportsMetadataLaunch: relaySupportsMetadataLaunch, relaySupportsMetadataAssignment: relaySupportsMetadataAssignment, relaySupportsMetadataLifecycle: relaySupportsMetadataLifecycle);
            if (sent)
            {
                failedAt = null;
                Set(new(!share ? "sharing-off" : publisher.LastSentHeld ? "discovery-held" : "published", publisher.SkippedInvalidIds));
            }
            else if (share && source.Held is not null) { Set(Status with { Result = "discovery-held", NextRetry = null }); }
            else { Set(Status with { SkippedInvalidIds = publisher.SkippedInvalidIds }); }
            return sent;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException or TimeoutException or WebSocketException or JsonException
            || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var failures = Status.Failures < int.MaxValue ? Status.Failures + 1 : int.MaxValue;
            retry = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))));
            failedAt = clock.GetTimestamp();
            var failure = e switch
            {
                RegistryPublicationRefusedException refused => "refused:" + refused.Reason,
                InvalidDataException or JsonException => "invalid-snapshot", ObjectDisposedException => "transport",
                InvalidOperationException => "refused", TimeoutException => "timeout", _ => "transport",
            };
            Set(new("failed", publisher.SkippedInvalidIds, failures, clock.GetUtcNow() + retry, failure));
            return false;
        }
    }

    void Set(FleetPublicationStatus next)
    {
        if (Status == next) { return; }
        Volatile.Write(ref status, next);
        log?.Invoke($"fleet registry: {next.Result}; skipped invalid ids {next.SkippedInvalidIds}; failures {next.Failures}; {next.Failure}");
        Changed?.Invoke();
    }

    // relaySupportsSessionId is what this connection's relay advertised; each connection passes its own.
    public async Task RunAsync(Func<JsonElement, CancellationToken, Task> put, Task disconnected, CancellationToken ct = default, bool relaySupportsSessionId = false,
        bool relaySupportsEvidence = false, bool relaySupportsSessionRole = false, bool relaySupportsLaunchOffers = false, bool relaySupportsDisplayRole = false,
        bool relaySupportsHealth = false, int relayRecordMaxBytes = RegistryStreamProtocol.LegacyMaxRecordBytes, bool relaySupportsLaneErrors = false, bool relaySupportsFieldObservedAt = false,
        bool relaySupportsLaneDelivery = false, bool relaySupportsAwaitingAnswer = false, bool relaySupportsModelContext = false, bool relaySupportsDevBoxKeepAwake = false, bool relaySupportsScreenProof = false, bool relaySupportsSessionHealth = false, bool relaySupportsPages = false, bool relaySupportsFieldObservedAtV2 = false, bool relaySupportsDurableErrors = false, bool relaySupportsShards = false, bool relaySupportsWait = false, bool relaySupportsLaunchSeatRoles = false, bool relaySupportsExecutionIdentity = false, bool relaySupportsLaneHold = false, bool relaySupportsLastTool = false, bool relaySupportsTurn = false, bool relaySupportsTurnHold = false, bool relaySupportsHostBuild = false, bool relaySupportsHostState = false, bool relaySupportsLoadBand = false, bool relaySupportsRosterStats = false, bool relaySupportsReplaces = false, bool relaySupportsStopIntent = false, bool relaySupportsActivityTimes = false, bool relaySupportsDoorbell = false, bool relaySupportsMetadataLaunch = false, bool relaySupportsMetadataAssignment = false,
        bool relaySupportsMetadataLifecycle = false)
    {
        ct.ThrowIfCancellationRequested();
        if (disconnected.IsCompleted) { await disconnected; return; }
        publisher.ConnectionStarted();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var subscription = source.Subscribe();
        var wake = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        var removals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
        void Signal() => wake.Writer.TryWrite(clock.GetTimestamp());
        metadataCommitted += Signal;
        var observing = ObserveAsync(stop.Token);
        // The initial snapshot covers bootstrap events already drained by the observer.
        wake.Reader.TryRead(out _);
        removals.Reader.TryRead(out _);
        var loop = LoopAsync(stop.Token);
        try { await await Task.WhenAny(loop, observing, disconnected).WaitAsync(ct); }
        finally
        {
            metadataCommitted -= Signal;
            await stop.CancelAsync();
            try { await Task.WhenAll(loop, observing); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ObserveAsync(CancellationToken token)
        {
            await foreach (var change in subscription.Events.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (change.Name == Events.SessionRemove) { Interlocked.CompareExchange(ref removalSeen, clock.GetTimestamp(), 0); removals.Writer.TryWrite(true); }
                else { Signal(); }
            }
        }

        async Task LoopAsync(CancellationToken token)
        {
            var force = true;
            // RosterStats: when the first change not yet published was seen; a put that sends it gives the publication delay.
            long? pendingSince = null;
            // Before every attempt, a retry included: the earliest change or removal not yet published.
            void Pending()
            {
                if (wake.Reader.TryPeek(out var first)) { pendingSince = Math.Min(pendingSince ?? first, first); }
                if (Interlocked.Exchange(ref removalSeen, 0) is var removed and not 0) { pendingSince = Math.Min(pendingSince ?? removed, removed); }
            }
            while (true)
            {
                Pending();
                var sent = await PollAsync(put, force, token, relaySupportsSessionId, relaySupportsEvidence, relaySupportsSessionRole, relaySupportsLaunchOffers, relaySupportsDisplayRole, relaySupportsHealth, relayRecordMaxBytes, relaySupportsLaneErrors, relaySupportsFieldObservedAt, relaySupportsLaneDelivery, relaySupportsAwaitingAnswer, relaySupportsModelContext, relaySupportsDevBoxKeepAwake, relaySupportsScreenProof, relaySupportsSessionHealth, relaySupportsPages, relaySupportsFieldObservedAtV2, relaySupportsDurableErrors, relaySupportsShards, relaySupportsWait, relaySupportsLaunchSeatRoles, relaySupportsExecutionIdentity, relaySupportsLaneHold, relaySupportsLastTool, relaySupportsTurn,
                    relaySupportsTurnHold: relaySupportsTurnHold, relaySupportsHostBuild: relaySupportsHostBuild, relaySupportsHostState: relaySupportsHostState, relaySupportsLoadBand: relaySupportsLoadBand, relaySupportsRosterStats: relaySupportsRosterStats, relaySupportsReplaces: relaySupportsReplaces, relaySupportsStopIntent: relaySupportsStopIntent, relaySupportsActivityTimes: relaySupportsActivityTimes, relaySupportsDoorbell: relaySupportsDoorbell, relaySupportsMetadataLaunch: relaySupportsMetadataLaunch, relaySupportsMetadataAssignment: relaySupportsMetadataAssignment, relaySupportsMetadataLifecycle: relaySupportsMetadataLifecycle);
                if (sent) { force = false; }
                if (sent && pendingSince is { } since) { Published?.Invoke(clock.GetElapsedTime(since)); }
                // Sent, or nothing to send (a change that left the record as it was): either way nothing is pending now.
                if (sent || failedAt is null) { pendingSince = null; }
                var backoff = failedAt is { } at ? retry - clock.GetElapsedTime(at) : TimeSpan.Zero;
                if (backoff > TimeSpan.Zero)
                {
                    await Task.Delay(backoff, clock, token);
                    continue;
                }
                var heartbeat = publisher.UntilHeartbeat;
                await WaitAsync(heartbeat > TimeSpan.Zero ? heartbeat : TimeSpan.Zero, token);
                if (!removals.Reader.TryRead(out _) && wake.Reader.TryPeek(out var changedAt))
                {
                    // Keep the first wake until this fixed window ends, even under continuous changes.
                    var coalescing = TimeSpan.FromMilliseconds(75) - clock.GetElapsedTime(changedAt);
                    // Confirmed removals interrupt coalescing, including a window already in progress.
                    if (coalescing > TimeSpan.Zero) { await WaitAsync(coalescing, token, removalsOnly: true); }
                    removals.Reader.TryRead(out _);
                }
                Pending();
                wake.Reader.TryRead(out _);
            }
        }

        async Task WaitAsync(TimeSpan delay, CancellationToken token, bool removalsOnly = false)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task change = removalsOnly ? Task.Delay(Timeout.InfiniteTimeSpan, waiting.Token)
                : wake.Reader.WaitToReadAsync(waiting.Token).AsTask();
            var removal = removals.Reader.WaitToReadAsync(waiting.Token).AsTask();
            var timer = Task.Delay(delay, clock, waiting.Token);
            try { await Task.WhenAny(change, removal, timer); }
            finally
            {
                await waiting.CancelAsync();
                try { await Task.WhenAll(change, removal, timer); }
                catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
        }
    }
}
