using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// launch.trust.answer (docs/protocol/v1-launch.md, "Folder trust"): a person answering a launched
// agent's folder-trust question from one of their devices. Trusting a folder lets the agent run
// what is in it, so only a person may, and only from a device of theirs:
//   * through the relay only, on a channel from that device (SessionService refuses the op on
//     this machine's pipe, which agents, the MCP server and the Home Assistant connector reach);
//   * with a command that device signed for this machine, this question and this choice;
//   * from a device the relay lists as the PWA or the Windows app, never a machine;
//   * and from a device a person approved at this machine (launch.remoteFolderTrustDevices):
//     the relay's kind is what a device says it is, and anything holding the account's token
//     (an agent on another machine, say) can make a key and say "pwa";
//   * and only where the machine allows it (launch.remoteFolderTrust), is not read-only, and
//     agent-ha-bridge is not running (LaunchService checks those, and the window).
public sealed class FolderTrustAnswers(P256KeyPair key, ISessionLauncher launcher, Action<string>? log = null, TimeProvider? time = null)
{
    readonly Action<string> log = log ?? (_ => { });
    readonly TimeProvider time = time ?? TimeProvider.System;
    Func<IReadOnlyList<PresenceEntry>>? presence;
    public RemoteAuthorization? Trust { get; init; }

    // The relay's kinds for a device a person answers from.
    static readonly HashSet<string> PersonKinds = new(["pwa", "app"], StringComparer.Ordinal);

    public void Attach(RelayClient? relay) => Volatile.Write(ref presence, relay is null ? null : () => relay.Presence);

    // For tests: who the relay says is connected.
    internal void AttachPresence(Func<IReadOnlyList<PresenceEntry>>? devices) => Volatile.Write(ref presence, devices);

    // hello's launch.trust, on a channel through the relay.
    public bool Available => Volatile.Read(ref presence) is not null && launcher.AnswersTrust;

    public async Task<TrustAnswerResult> AnswerAsync(string peer, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) { throw new ArgumentException($"{TrustProtocol.Answer} needs a question, a choice and a command"); }
        TrustAnswerRequest? request;
        try { request = data.Deserialize<TrustAnswerRequest>(ProtocolJson.Options); }
        catch (JsonException e) { throw new ArgumentException($"{TrustProtocol.Answer} could not be read: {e.Message}"); }
        if (request?.Command is null || request.Question is null || request.Choice is null) { throw new ArgumentException($"{TrustProtocol.Answer} needs a question, a choice and a command"); }
        if (request.Choice is not (TrustProtocol.Trust or TrustProtocol.Quit)) { return Refused(peer, $"the choice is '{TrustProtocol.Trust}' or '{TrustProtocol.Quit}'"); }
        var (c, signer, problem) = Check(peer, request.Command, TrustProtocol.Action(request.Choice), request.Question, "folder trust", "question");
        if (c is null) { return Refused(peer, problem!); }
        return await launcher.AnswerTrustAsync(Guid.Parse(c.Request), request.Question, request.Choice == TrustProtocol.Trust, peer, $"{signer!.Kind} {peer[..8]}");
    }

    // #1008: why a launch's Bypass Permissions yes is not a person's own, for this launch and the warning their device showed; null when it is.
    // The same checks as a folder-trust answer, with launch.remoteFolderTrust on and the device approved at the machine. allowExpired: null
    // also for a yes refused only for having expired, which only a resend of a launch it already admitted may rely on (#9086 review).
    public string? BypassRefusal(string peer, SignedCommand command, string request, bool allowExpired = false)
    {
        var (c, _, problem) = launcher.RemoteFolderTrust ? Check(peer, command, TrustProtocol.Bypass, request, "the Bypass Permissions warning", "launch", allowExpired)
            : (null, null, "Bypass Permissions is confirmed from a device only while launch.remoteFolderTrust is on; answer at the machine");
        problem ??= !launcher.TrustDevices.Contains(peer) ? LaunchService.NotApproved(peer)
            : c!.Request != request ? "the command is for another launch"
            : c.Target.Shown != TrustProtocol.BypassShown ? "the command is not for the Bypass Permissions warning this machine shows" : null;
        if (problem is not null && !allowExpired) { log($"bypass confirmation refused from {peer[..Math.Min(8, peer.Length)]}: {problem}"); }
        return problem;
    }

    (CommandBody? Command, PresenceEntry? Signer, string? Problem) Check(string peer, SignedCommand command, string action, string target, string answers, string targetIs,
        bool allowExpired = false)
    {
        if (Volatile.Read(ref presence) is not { } devices) { return (null, null, "this machine is not connected to the relay now"); }
        var (c, problem) = SignedCommands.Verify(key, command, action, time.GetUtcNow(), allowExpired);
        if (c is null) { return (null, null, problem!); }
        if (Trust is { } trust && (!trust.HasRole(peer, TrustedPeerStore.Person) || !trust.PersonKey(command.By)))
        {
            return (null, null, $"only an independently pinned person key may answer {answers}");
        }
        var me = Wire.DeviceId(key.Public);
        if (c.To != me) { return (null, null, "the command is for another machine to act on"); }
        if (c.Target.Session != target) { return (null, null, $"the command is for another {targetIs}"); }
        // The device that signed is the one asking, and a person's: a machine of the account can
        // make a key and sign with it, so the MAC alone says nothing about who pressed.
        if (c.Principal.Device != peer) { return (null, null, "the command must come from the device that signed it"); }
        if (c.Principal.Device == me) { return (null, null, "this machine cannot answer for a person"); }
        // One reading of the relay's list, which it replaces as devices come and go: the device
        // checked is the device named.
        var signer = devices().FirstOrDefault(d => d.Id == peer);
        return NotAPerson(signer) is { } who ? (null, null, who) : (c, signer, null);
    }

    // Why this device cannot answer by what the relay lists it as, or null for a person's device
    // connected now: shared with the questions each device is shown, so none is offered buttons
    // that would only be refused.
    public string? NotAPerson(string peer) => Trust?.HasRole(peer, TrustedPeerStore.Person) == false
        ? "only an independently pinned person key may answer folder trust"
        : Volatile.Read(ref presence) is { } devices ? NotAPerson(devices().FirstOrDefault(d => d.Id == peer)) : "this machine is not connected to the relay now";

    static string? NotAPerson(PresenceEntry? d) =>
        d is null ? "the device that signed the command is not connected to the relay now"
        : !PersonKinds.Contains(d.Kind) ? "only a person's phone, browser or Windows app can answer a folder-trust question" : null;

    TrustAnswerResult Refused(string peer, string why)
    {
        log($"folder-trust answer refused from {peer[..Math.Min(8, peer.Length)]}: {why}");
        return new TrustAnswerResult(TrustAnswerOutcome.Refused, why);
    }
}
