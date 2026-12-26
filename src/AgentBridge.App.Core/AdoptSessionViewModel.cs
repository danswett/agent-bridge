using AgentBridge.Local;
using AgentBridge.Protocol;
using System.Text.Json;

namespace AgentBridge.App.Core;

public enum AdoptSessionState { Idle, Confirming, Adopting, Waiting, Expired, Refused, Unconfirmed }

// Bound to one session. The card supplies fresh eligibility (found, current, no credential).
// The callback uses non-generic CallAsync on this machine's person-authenticated pipe,
// never a relay channel, so an unusable success result is not a host refusal.
public sealed class AdoptSessionViewModel(string session, bool isLocal, Func<bool> eligible,
    Func<AgentAdoptRequest, Task<JsonElement>> adopt, TimeProvider? time = null) : Observable
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    AdoptSessionState state;
    string scope = AgentProtocol.ScopeRead;

    public AdoptSessionState State => state;
    public bool Available => isLocal && eligible();
    public bool CanConfirm => State == AdoptSessionState.Confirming && Available;
    public ConfirmChoice DefaultChoice => ConfirmChoice.Cancel;
    public DateTimeOffset? ExpiresAt { get; private set; }
    public string ConfirmText => scope switch
    {
        AgentProtocol.ScopeReadReplyLaunch => "Let this session read, reply to and launch sessions? The host gives it a credential only when it asks from inside this session.",
        AgentProtocol.ScopeReadReply => "Let this session read and reply to other sessions? It cannot launch sessions. The host gives it a credential only when it asks from inside this session.",
        _ => "Let this session read other sessions? It cannot reply or launch sessions. The host gives it a credential only when it asks from inside this session.",
    };

    public string StatusText => State switch
    {
        AdoptSessionState.Adopting => "Asking this machine to allow the session.",
        AdoptSessionState.Waiting => "Allowed. The session may already have a credential; its claim status is unknown here.",
        AdoptSessionState.Expired => "The host's reported deadline has expired. Check at this machine whether the session has a valid credential.",
        AdoptSessionState.Refused => "This session could not be allowed. Check that it is still eligible on this machine.",
        AdoptSessionState.Unconfirmed => "The result is unconfirmed. Check at this machine before trying again; the host may have allowed the session.",
        _ => "",
    };

    public void Open(string requestedScope = AgentProtocol.ScopeRead)
    {
        if (!Available || State is AdoptSessionState.Confirming or AdoptSessionState.Adopting or AdoptSessionState.Waiting) { return; }
        if (!AgentProtocol.AdoptableScopes.Contains(requestedScope, StringComparer.Ordinal))
        { throw new ArgumentException("Only read, read+reply or read+reply+launch can be adopted.", nameof(requestedScope)); }
        scope = requestedScope;
        ExpiresAt = null;
        Change(AdoptSessionState.Confirming);
    }

    public void Cancel()
    {
        if (State == AdoptSessionState.Confirming) { Change(AdoptSessionState.Idle); }
    }

    public async Task ConfirmAsync()
    {
        if (State != AdoptSessionState.Confirming) { return; }
        if (!Available) { Change(AdoptSessionState.Refused); return; }
        var request = new AgentAdoptRequest { Session = session, Scope = scope };
        Change(AdoptSessionState.Adopting);
        try
        {
            var result = await adopt(request);
            if (result.ValueKind != JsonValueKind.Object)
            { Change(AdoptSessionState.Unconfirmed); return; }
            AgentAdoptResult? answer;
            try { answer = result.Deserialize<AgentAdoptResult>(ProtocolJson.Options); }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException)
            { Change(AdoptSessionState.Unconfirmed); return; }
            if (answer is null || answer.Session != request.Session || answer.Scope != request.Scope || answer.ExpiresAt == default)
            { Change(AdoptSessionState.Unconfirmed); return; }
            ExpiresAt = answer.ExpiresAt;
            Change(answer.ExpiresAt > clock.GetUtcNow() ? AdoptSessionState.Waiting : AdoptSessionState.Expired);
        }
        catch (HostErrorException) { Change(AdoptSessionState.Refused); }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or HostRestartedException or JsonException)
        { Change(AdoptSessionState.Unconfirmed); }
        finally
        {
            // Unexpected faults propagate, but must not leave the UI claiming a request is pending.
            if (State == AdoptSessionState.Adopting) { Change(AdoptSessionState.Unconfirmed); }
        }
    }

    public void Refresh()
    {
        if (State == AdoptSessionState.Waiting && ExpiresAt <= clock.GetUtcNow()) { state = AdoptSessionState.Expired; }
        RaiseAll();
    }

    void Change(AdoptSessionState next) { state = next; RaiseAll(); }
}
