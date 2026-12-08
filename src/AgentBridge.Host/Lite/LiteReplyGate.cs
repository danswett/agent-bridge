using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

public static class LiteCodes
{
    public const string NotReplyTarget = "notReplyTarget";
    public const string Busy = "busy";
    public const string LaneStopped = "laneStopped";
    public const string ComposerNotEmpty = "composerNotEmpty";
    public const string NoSuchSession = "noSuchSession";
    // A node id could not be resolved because session discovery is held (docs/design/reply-deduplication.md): the
    // session may be live but not listed yet. Nothing was typed; a retry may deliver.
    public const string SessionResolutionIncomplete = "sessionResolutionIncomplete";
    // Busy-Claude queue (docs/message-delivery.md): a relay message to this session is still held, or the status store is full. Nothing was typed.
    // Neither is busy: busy triggers the one HA fallback, which would bypass the depth cap.
    public const string QueueHeld = "queueHeld";
    public const string StatusFull = "statusFull";
}

public sealed record GateDecision(bool Allowed, string? Code, string? Reason)
{
    public static GateDecision Allow() => new(true, null, null);
    public static GateDecision Refuse(string reason) => new(false, LiteCodes.NotReplyTarget, reason);
}

// Decides whether a session may be typed into by a verified lite message. The host composes
// every registered gate as OR (any Allowed wins): forced-ask sessions launched here or
// allow-all sessions with the all-launched switch or the master-switch-plus-exact-id grant.
public interface IReplyTargetGate
{
    Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession);
}

// What this host knows of a session: the permission mode it launched it with, if it launched it.
public interface ILiteLaunches
{
    string? PermissionsOf(string session);
    // Permission text is not proof: only a live, verified isolation implementation may opt in.
    bool HasForcedAskProof(string session) => false;
}

// Registers the delivery routine's forced-ask and allowlisted allow-all gates;
// the routine never names a gate itself.
public static class LiteComposition
{
    public static LiteDeliver Create(ISessionSource source, ISessionReplier replier, IConsoleInjector injector, Func<AgentMessagingSettings> currentSettings, Func<bool> modeOn, Func<string?> account, LaunchService launcher, string folder, P256KeyPair key, Action<string> log, SessionDrivers? drivers = null, DeliveryGate? gate = null, Func<RosterVerifier?>? roster = null)
    {
        var launches = new LiteLaunchLog(id => LiveProcess(source, id), folder, key, log, ProcessEnded);
        launcher.SessionStarted += launches.Launched;
        source.Changed += (_, _) => launches.Prune();
        // Only the host raises FleetTargetStarted, from its own launch path; nothing a caller or session sends sets it.
        var fleet = new FleetTargets(id => LiveProcess(source, id), launcher.OwnsFleetTarget, source.RemovalRevision);
        launcher.FleetTargetStarted += fleet.Launched;
        source.Changed += (_, change) => { if (change.Kind == SessionChangeKind.Removed) { fleet.Forget(change.Id, change.Revision); } };
        var fleetGate = new FleetTargetGate(fleet, roster ?? (() => null));
        IReplyTargetGate[] gates = [new ForcedAskGate(launches), new AllowlistedAllTargetsGate(launches, currentSettings), fleetGate];
        // The lane (S4) exists only when the host supplies its delivery gate. It stays off until laneDelivery is on; the one pump
        // wakes on the composition's Offered event, and S6 owns stopping it.
        LaneComposition? lane = null; DeliveryDispatchPump? pump = null; LaneNoticeSink? notices = null;
        Func<AgentMessagingSettings> fenceSettings = () => lane is null ? currentSettings() : lane.ReadSettings();
        var targetFence = TargetFence(launches, fenceSettings, modeOn);
        if (gate is not null)
        {
            lane = new LaneComposition(currentSettings, modeOn, gate, replier, LaneScreens.Create(source, injector, TimeProvider.System, log, ProcessEnded), folder, log,
                recovery: RecoveryFence(source, targetFence, account)) { ReceivingAccount = account };
            pump = new DeliveryDispatchPump(lane, source, log, startHeld: true);
            notices = new LaneNoticeSink(lane);
        }
        var busyStore = new BusyQueueStore(TimeProvider.System);
        return new LiteDeliver(gates, source, replier, injector, log, targetFence: targetFence, account: account) { FleetFence = (id, machine) => fleetGate.Fence(id, machine, () => modeOn() && fenceSettings().RemoteEnabled), Receiver = new(Wire.DeviceId(key.Public), Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))), Drivers = drivers, ClaudeBusyQueue = () => modeOn() && currentSettings().ClaudeBusyQueue, BusyStore = busyStore, Watcher = new BusyQueueWatcher(busyStore, TimeProvider.System), ArmKeeper = new BusyQueueArmKeeper(busyStore, TimeProvider.System), Composition = lane, Pump = pump, Notices = notices };
    }

    internal static Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> RecoveryFence(
        ISessionSource source, Func<string, Func<bool>> targetFence, Func<string?> account) => saved =>
    {
        bool Revoked() => account() is { Length: > 0 } signedIn && signedIn != saved.Account ||
            source.ProcessOf(saved.Target) is { Id: > 0, StartedAt: not null } process && process != saved.Process;
        bool Current() => account() == saved.Account && targetFence(saved.Target)() &&
            source.ProcessOf(saved.Target) == saved.Process &&
            source.GetForDelivery(saved.Target) is { Question: null } live && SubmitGuard.Supports(live.Agent) &&
            live.ProcessId == saved.Process.Id && live.Status is SessionStatus.Idle or SessionStatus.Working &&
            (saved.Address == saved.Target || LiteDeliver.FromNodeId(source, saved.Address, out _) == saved.Target);
        return (Current, Revoked);
    };

    internal static Func<string, Func<bool>> TargetFence(LiteLaunchLog launches, Func<AgentMessagingSettings> settings, Func<bool> modeOn)
    {
        var ask = new ForcedAskGate(launches);
        var all = new AllowlistedAllTargetsGate(launches, settings);
        return id =>
        {
            var admitted = launches.Capture(id);
            return () => modeOn() && settings().RemoteEnabled && admitted is not null && launches.Capture(id) == admitted
                && (ask.Allows(id) || all.Allows(id));
        };
    }

    internal static bool ProcessEnded(SessionProcess bound)
    {
        try
        {
            using var process = Process.GetProcessById(bound.Id);
            return process.HasExited || new DateTimeOffset(process.StartTime.ToUniversalTime()) != bound.StartedAt;
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return false; }
    }

    static SessionProcess? LiveProcess(ISessionSource source, string id)
    {
        if (source.Get(id) is not { ProcessId: { } pid } || source.ProcessOf(id) is not { StartedAt: { } at } bound || bound.Id != pid) { return null; }
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited && new DateTimeOffset(process.StartTime.ToUniversalTime()) == at ? bound : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return null; }
    }
}

// The launch log alone cannot prove isolation, including after a restart.
public sealed class ForcedAskGate(ILiteLaunches launches) : IReplyTargetGate
{
    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession) =>
        Task.FromResult(Allows(targetSession) ? GateDecision.Allow() : GateDecision.Refuse("forcedAskUnproven"));

    internal bool Allows(string targetSession) =>
        launches.PermissionsOf(targetSession) == LaunchProtocol.Ask && launches.HasForcedAskProof(targetSession);
}

// Either the all-launched switch or the existing master-plus-list grant, for live launches here.
public sealed class AllowlistedAllTargetsGate(ILiteLaunches launches, Func<AgentMessagingSettings> currentSettings) : IReplyTargetGate
{
    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession)
        => Task.FromResult(Allows(targetSession) ? GateDecision.Allow() : GateDecision.Refuse("the allow-all session is not a live launch here with an enabled grant"));

    internal bool Allows(string targetSession)
    {
        var settings = currentSettings();
        return launches.PermissionsOf(targetSession) == LaunchProtocol.AllowAll
            && settings.RemoteEnabled
            && (settings.AllowAllLaunchedTargets || (settings.AllowAllTargets && settings.AllowAllTargetSessions.Contains(targetSession, StringComparer.Ordinal)));
    }
}

// Relay A (owner, Nov 20 12:37 PT): sessions this host started for Home Assistant's launch path, a fleet launch or an agent under a grant,
// in memory only. An entry is the exact session id and the process LaunchService started (or one under it: an npm shim's cmd.exe) at its
// exact creation time; unreadable refuses and keeps it, a known other process ends it. Only a newer LaunchService generation replaces an
// entry; ended and removed entries stay as a floor until a restart, so a late note never brings an ended launch back.
public sealed class FleetTargets(Func<string, SessionProcess?> live, Func<Started, Started, bool?> owns, Func<string, long?>? removal = null)
{
    sealed record Entry(Started? Live, long Generation, long Seen, long Removed);
    readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    // A note counts only if process registration was at or after the latest removal.
    public void Launched(string session, FleetLaunch note) => entries.AddOrUpdate(session,
        _ => new(note.Process, note.Generation, note.Seen, 0),
        (_, held) => note.Generation > held.Generation && note.Seen >= held.Removed ? new(note.Process, note.Generation, note.Seen, held.Removed) : held);

    // A removal ends a launch seen before its revision, never a relaunch seen after; a person's re-add makes no note, so is never a target.
    public void Forget(string session, long revision) => entries.AddOrUpdate(session,
        _ => new(null, 0, 0, revision),
        (_, held) => held with { Live = held.Seen >= revision ? held.Live : null, Removed = Math.Max(held.Removed, revision) });

    Entry? Read(string session)
    {
        if (removal is not null)
        {
            if (removal(session) is not { } revision) { return null; }
            Forget(session, revision);
        }
        return entries.GetValueOrDefault(session);
    }

    internal bool Retired(string session, Started admitted) => Read(session) is { } held && held.Live != admitted;

    internal Started? Capture(string session)
    {
        if (Read(session) is not { } held || held.Live is not { } launched) { return null; }
        var own = live(session) is { StartedAt: { } at } process ? owns(launched, new(process.Id, at)) : null;
        // Only this entry, never a newer launch's; retried so a concurrent removal's tombstone cannot drop the ending.
        while (own == false && entries.TryGetValue(session, out var seen) && seen.Generation == held.Generation && seen.Live == launched &&
            !entries.TryUpdate(session, seen with { Live = null }, seen)) { }
        // A removal or newer launch during the walk wins: only the entry still holding this launch admits.
        return own == true && Read(session) is { } now && now.Generation == held.Generation && now.Live == launched ? launched : null;
    }
}

// A fleet target is typed into only for a sender this host's pinned roster, verified recently, serves as a host (the machine, not the
// agent principal); anything else refuses. Prompts stay person-only: LiteDeliver types only into a session with no question.
public sealed class FleetTargetGate(FleetTargets targets, Func<RosterVerifier?> roster) : IReplyTargetGate
{
    public const string Reason = "the session is not a fleet target for a serving-host sender";
    // HostRosterObserve refreshes about every five minutes while connected; past this bound a pinned host refuses until one verifies.
    public static readonly TimeSpan MaxRosterAge = TimeSpan.FromMinutes(15);

    // Only a host refreshing its roster (observe or enforce) has fleet targets: in "off" mode an enrollment can still feed the reader once.
    internal static Func<RosterVerifier?> Refreshed(Func<string> mode, Func<RosterVerifier?> fresh) =>
        () => mode() is SecuritySettings.Observe or SecuritySettings.Enforce ? fresh() : null;

    public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession) =>
        Task.FromResult(targets.Capture(targetSession) is not null && Serves(env.Body.Principal.Machine) == true ? GateDecision.Allow() : GateDecision.Refuse(Reason));

    // Unknown ownership/roster holds; a proven launch retirement or sender removal revokes.
    internal (Func<bool> Current, Func<bool> Removed) Fence(string session, string machine, Func<bool> on)
    {
        var admitted = targets.Capture(session);
        return (() => on() && admitted is not null && targets.Capture(session) == admitted && Serves(machine) == true,
            () => admitted is not null && targets.Retired(session, admitted) || Serves(machine) == false);
    }

    bool? Serves(string machine)
    {
        RosterVerifier? verified;
        try { verified = roster(); }
        catch (InvalidOperationException) { return null; }
        if (verified is null) { return null; }
        lock (verified)
        {
            return verified.Serving.TryGetValue(machine, out var add) && !verified.SignerKeyCollides(add) && verified.State.Device(machine)?.Kind == RosterKinds.Host;
        }
    }
}
