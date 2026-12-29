using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed class RemoteAuthorization : IDisposable
{
    static readonly HashSet<string> Reads = [Ops.Hello, Ops.SessionsList, Ops.SessionGet, Ops.SessionsSubscribe];
    static readonly HashSet<string> HostOperations = [Ops.Hello, UsageProtocol.Get,
        // read_machine_load (owner, m232): a host of this account reads this machine's load once for its own agents, as the person's
        // devices do; never subscribes.
        "load.get", TransferProtocol.Op, Lite.LiteReceiver.Op, Lite.LiteKill.Op, Lite.LiteAttachments.Op, Lite.FleetFlags.PeerOp,
        // #5551 S3 row 2: a target host revalidating, at its start slot, a launch this host forwarded; the same channel rule as the kill.
        Lite.LaunchSlotResponder.Op,
        // G9: a host of this account launching under a grant; the receiver judges the same channel rule and its own grant.
        FleetAutoLaunch.Op, FleetRemoteLaunch.Op, FleetRemoteEnd.Op];
    static readonly HashSet<string> PersonOperations =
    [
        .. Reads, Ops.SessionsFocus, Ops.SessionAnswer, Ops.SessionReply, Ops.SessionStop, Pauses.Op, Pauses.ListOp, SessionWindows.Show, SessionInput.Clear, SessionHeadless.Op, SessionQueueActions.Op, DisplayTitles.Op,
        // A session's earlier turns: a person's devices only, never the HA connector's service role,
        // whose connector-read profile is the latest exchange (docs/protocol/v1-history.md).
        HistoryProtocol.Op, ThumbnailProtocol.Op, QuestionProtocol.Op,
        Ops.AttachmentStart, Ops.AttachmentChunk, Ops.AttachmentDiscard,
        Ops.PushSubscribe, Ops.PushUnsubscribe, Ops.PushList,
        ApnsPushRequest.Subscribe, ApnsPushRequest.Unsubscribe, ApnsPushRequest.List,
        LaunchProtocol.Options, LaunchProtocol.Launch, TrustProtocol.Answer,
        UsageProtocol.Get, UsageProtocol.Subscribe,
        UpdateProtocol.Get, UpdateProtocol.Subscribe, UpdateProtocol.Check, UpdateProtocol.Install,
        AgentSignIn.Start, AgentSignIn.Cancel, AgentSignIn.Devices,
        ManageProtocol.Get, ManageProtocol.Subscribe, ManageProtocol.Restart, ManageProtocol.HooksRepair,
        ManageProtocol.Stop, ManageProtocol.ConfigGet, ManageProtocol.ConfigSet, ManageProtocol.HaTokenSet, ManageProtocol.AgentsSet,
        DiagnosticsProtocol.Get,
        "load.get", "load.subscribe", "load.unsubscribe",
    ];
    static readonly HashSet<string> HostCapabilities =
        [UsageProtocol.Capability, UsageProtocol.SharedCapability, TransferProtocol.ServeCapability, Capabilities.Load];

    readonly ConditionalWeakTable<SecureChannel, TrustedPeerLease> leases = new();
    readonly ITimer? timer;
    ChannelHub? hub;

    public bool Enabled { get; }
    public TrustedPeerStore Store { get; }
    public event Action? Changed;

    readonly Func<bool>? restrictionsOff;

    public RemoteAuthorization(bool enabled, TrustedPeerStore store, TimeProvider? time = null, Func<bool>? restrictionsOff = null)
    {
        this.restrictionsOff = restrictionsOff;
        Enabled = enabled;
        Store = store;
        if (enabled)
        {
            timer = (time ?? TimeProvider.System).CreateTimer(_ => Revalidate(), null,
                TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
        }
    }

    public void Attach(ChannelHub? next)
    {
        if (next is not null) { next.PeerAllowed = Allows; }
        Volatile.Write(ref hub, next);
        Revalidate();
    }

    public TrustedPeerLease? Lease(byte[]? key, string? account) =>
        key is null ? null : Store.Find(key, account);

    // Dispatched work must retain its channel's authorization, never adopt a reapproved pin.
    internal TrustedPeerLease? ChannelLease(SecureChannel channel) =>
        leases.TryGetValue(channel, out var lease) ? lease : null;

    public bool Allows(SecureChannel channel)
    {
        if (!Enabled) { return true; }
        if (!leases.TryGetValue(channel, out var lease))
        {
            var current = Lease(channel.PeerStatic, channel.Relay.AccountId);
            if (current is null) { return false; }
            lease = leases.GetValue(channel, _ => current);
        }
        return Store.Current(lease, channel.Relay.AccountId);
    }

    public bool HasRole(string device, string role) => !Enabled || Store.FindDevice(device)?.Role == role;

    public bool HasRole(SecureChannel channel, string role) =>
        !Enabled || (Allows(channel) && leases.TryGetValue(channel, out var lease) && lease.Role == role);

    // A device pinned at this machine with the person role, its lease current now. Unlike
    // HasRole, never true while pins are off: then only the relay's word says what a device is.
    public bool IsPinnedPerson(SecureChannel channel) =>
        Enabled && Allows(channel) && leases.TryGetValue(channel, out var lease) && lease.Role == TrustedPeerStore.Person;

    // Who may set a display title over the relay. Pins are off unless permissions.trustedPeers
    // turns them on, and pinning has no app path, so gating on IsPinnedPerson alone refused every
    // rename from the owner's own phone (#6361). With pins off, the relay's listing of the device
    // decides, as in HostEnrollment: a person app of this account (the relay's person kinds), never
    // a host, so another machine or the fleet tools on it cannot rename. That kind is the one the
    // device signed in with, and the relay holds it to the device's key; it is not a boundary against
    // a hostile client on the account, which with pins off may already reply, launch and stop.
    // Pins are that boundary (Phase 2, #6381). Agents here use the local pipe, which refuses them.
    // That person-only rule is itself Phase 2 (#9067): with agents.restrictions off, another machine
    // of the account may rename too, a relay-listed host with pins off or a current host pin with pins
    // on. The read-only service role stays refused. Unwired or unreadable means restrictions are on.
    bool MayRename(SecureChannel channel) => Enabled
        ? IsPinnedPerson(channel) || RestrictionsOff() && HasRole(channel, TrustedPeerStore.Host)
        : channel.Relay.Presence.Any(p => p.Id == channel.PeerId
            && (RelayPersonKinds.Contains(p.Kind) || RestrictionsOff() && p.Kind == "host"));

    // With pins off, the person is a device the relay lists under a person kind. Renaming may also be open to another host
    // (agents.restrictions off, above); question.input never is.
    bool IsRelayPerson(SecureChannel channel) =>
        channel.Relay.Presence.Any(p => p.Id == channel.PeerId && RelayPersonKinds.Contains(p.Kind));

    bool RestrictionsOff() => restrictionsOff?.Invoke() == true;

    internal static readonly IReadOnlySet<string> RelayPersonKinds = new HashSet<string>(["app", "pwa", "phone"]);

    public bool PersonKey(string? publicKey) => !Enabled ||
        (publicKey is not null && Store.FindEncoded(publicKey, StoreAccount())?.Role == TrustedPeerStore.Person);

    string? StoreAccount() => Volatile.Read(ref hub)?.Relay.AccountId;

    public Func<SecureChannel, string, JsonElement, Task<object?>> Handler(SessionService sessions, AgentAuditLog? launchAudit = null) => async (channel, op, data) =>
    {
        if (op == DisplayTitles.Op && !MayRename(channel))
        {
            throw new InvalidOperationException(Enabled
                ? $"This machine takes renames only from a device pinned to it as yours, and this one isn't (or its pin has expired). Rename the session in {Product.Name} on that machine instead."
                : $"Only your {Product.Name} app on a phone, browser or computer can rename a session. Rename it there instead.");
        }
        if (op == SessionWindows.Show && !IsPinnedPerson(channel))
        { throw new InvalidOperationException("showing a session window requires a current person pin"); }
        if (op == SessionInput.Clear && !IsPinnedPerson(channel))
        { throw new InvalidOperationException("clearing a session's input box requires a current person pin"); }
        if (op == SessionQueueActions.Op && !IsPinnedPerson(channel))
        { throw new InvalidOperationException("discarding a queued message requires a current person pin"); }
        if (op == SessionHeadless.Op && !IsPinnedPerson(channel))
        { throw new InvalidOperationException("converting a session to headless requires a current person pin"); }
        // The person's inbox verbs (#5970): a current person pin only, whatever the role sets say or whether pins are enforced.
        if (op == MailboxPersonCommands.Op) { return sessions.InboxFromDevice(channel, data, IsPinnedPerson(channel)); }
        var audit = op is LaunchProtocol.Launch or Ops.SessionAnswer ? launchAudit : null;
        var ingress = audit is null ? null : new GateLaunchIngress("relay", "person-client", $"person:{channel.PeerId}", audit.ControlWriterRun);
        // question.input only to a person's device (SensitiveFields): never another host or the fleet tools on it, whatever agents.restrictions says.
        if (!Enabled) { return await sessions.HandleAsync(channel, op, data, hello => DiagnosticsFor(channel, hello), op is Ops.SessionStop or Pauses.Op or SessionQueueActions.Op ? launchAudit : audit, ingress, person: IsRelayPerson(channel)); }
        if (!Allows(channel) || !leases.TryGetValue(channel, out var lease)) { throw new InvalidOperationException("the peer is not authorized"); }
        var operations = lease.Role switch
        {
            TrustedPeerStore.Person => PersonOperations,
            TrustedPeerStore.Host => HostOperations,
            TrustedPeerStore.Service => Reads,
            _ => throw new InvalidOperationException("the peer role is not authorized"),
        };
        if (!operations.Contains(op) && op != DisplayTitles.Op) { throw new InvalidOperationException("the peer role does not allow this operation"); }
        if (op == Ops.SessionGet && lease.Role != TrustedPeerStore.Person && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("include", out var include) && include.ValueKind == JsonValueKind.String && include.GetString() == "queue")
        { throw new InvalidOperationException("the peer role does not allow this operation"); }
        ReplyIntent ReplyIntentNow() => !channel.Closed.IsCompleted && Store.Current(lease, channel.Relay.AccountId)
            ? ReplyIntent.Steer : ReplyIntent.Unknown;
        return await sessions.HandleAsync(channel, op, data, hello => Shape(channel, hello), op is Ops.SessionStop or Pauses.Op or SessionQueueActions.Op ? launchAudit : audit, ingress,
            replyIntent: op == Ops.SessionReply && lease.Role == TrustedPeerStore.Person ? ReplyIntentNow : null, person: lease.Role == TrustedPeerStore.Person);
    };

    // What the peer's role lets its hello say. Also what hello.changed compares at each later look
    // (#651), so the role is read as it is then, and a pin that has gone since sees nothing.
    HelloResult Shape(SecureChannel channel, HelloResult hello)
    {
        var role = Allows(channel) && leases.TryGetValue(channel, out var lease) ? lease.Role : null;
        hello = DiagnosticsFor(channel, hello);
        return hello with
        {
            // machine.restore names sessions (#780): only for a role that may read them.
            Machine = role is TrustedPeerStore.Person or TrustedPeerStore.Service ? hello.Machine : hello.Machine with { Restore = null },
            Capabilities = [.. hello.Capabilities.Where(c => role switch
            {
                TrustedPeerStore.Service => c == Capabilities.SessionsRead,
                TrustedPeerStore.Host => HostCapabilities.Contains(c),
                TrustedPeerStore.Person => c != TransferProtocol.ServeCapability,
                _ => false,
            })],
        };
    }

    HelloResult DiagnosticsFor(SecureChannel channel, HelloResult hello) => hello with
    {
        Capabilities = [.. hello.Capabilities.Where(c => c is not (SessionWindows.Capability or SessionInput.Capability or SessionHeadless.Capability or SessionQueueActions.DiscardCapability or SessionQueueActions.PromoteCapability or SessionQueueActions.DeliverCapability or MailboxPersonCommands.Op) || IsPinnedPerson(channel))],
        Machine = hello.Machine with
        {
            DiagnosticsReason = hello.Machine.DiagnosticsReason is null ? null
                : !Enabled ? DiagnosticsProtocol.PinningOff
                : !IsPinnedPerson(channel) ? DiagnosticsProtocol.NoPersonLease
                : DiagnosticsProtocol.NotOffered,
        },
    };

    public void Revalidate()
    {
        if (!Enabled) { return; }
        Volatile.Read(ref hub)?.RevalidatePeers();
        Changed?.Invoke();
    }

    public object Manage(string op, JsonElement data)
    {
        try
        {
            switch (op)
            {
                case "host.peers.status":
                    var pins = Store.Pins;
                    return new { enabled = Enabled, problem = Store.Problem, pins };
                case "host.peers.reset":
                    Store.Reset();
                    return new { reset = true };
                case "host.peers.put":
                    var key = ReadKey(data);
                    if (!data.TryGetProperty("role", out var roleValue) || roleValue.ValueKind != JsonValueKind.String
                        || roleValue.GetString() is not { } role) { throw new ArgumentException("a peer role is required"); }
                    if (!data.TryGetProperty("expiresAt", out var expiryValue) || expiryValue.ValueKind != JsonValueKind.String
                        || !expiryValue.TryGetDateTime(out var timestamp) || timestamp.Kind == DateTimeKind.Unspecified
                        || !expiryValue.TryGetDateTimeOffset(out var expiry)) { throw new ArgumentException("a valid expiry timestamp is required"); }
                    return Store.Put(key, role, expiry);
                case "host.peers.revoke":
                    Store.Revoke(ReadKey(data));
                    return new { revoked = true };
                default:
                    throw new ArgumentException("unknown trusted-peer management operation");
            }
        }
        finally { Revalidate(); }
    }

    static byte[] ReadKey(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("publicKey", out var encoded)
            || encoded.ValueKind != JsonValueKind.String || BlobFormat.FromBase64Url(encoded.GetString()) is not { } key)
        {
            throw new ArgumentException("a full public key is required");
        }
        return key;
    }

    public void Dispose() => timer?.Dispose();
}
