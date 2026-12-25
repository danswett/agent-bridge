using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Owner P0 (Dec 14): session.input.clear. The clear holds the session's delivery claim and the one typing slot, as a ring does,
// so no message and no other typist lands between its read and its keys. A parked ring retires once the box stays empty
// (DoorbellRinger.Check) and the lane rings again; nothing else is re-armed here. The log line carries no words.
internal sealed class SessionInputClear(Func<string, Func<string, bool>, string?, ClearInputResult> clear, DeliveryGate gate, Action<string> log)
{
    public SessionInputClear(CopilotDoorbellComposer composer, DeliveryGate gate, Action<string> log)
        : this((session, rung, confirm) => composer.Clear(session, rung, confirm, () => true), gate, log) { }

    // The host's own ring or probe for this session, the only text cleared without a confirmation. A compact ring (#6669) names no id.
    internal static bool Rung(string session, string text) =>
        Doorbell.Parse(text) is { } ring && (ring.Session.Length == 0 || FleetSessionId.Names(ring.Session, session)) || text == Doorbell.Probe(session);

    public Task<ClearInputResult> ClearAsync(ClearInputRequest request) => Task.Run(() =>
    {
        var result = Clear(request);
        log($"input clear {FleetSessionId.Short(request.Id) ?? "?"}: {result.Outcome.ToString().ToLowerInvariant()}{(result.Chars is { } n ? $" chars={n}" : "")}");
        return result;
    });

    ClearInputResult Clear(ClearInputRequest request)
    {
        var claim = Guid.NewGuid();
        if (!gate.TryClaim(request.Id, claim)) { return new(ClearInputOutcome.Refused, "a message is being delivered to this session; try again in a moment"); }
        try
        {
            if (!gate.TryTypeNow()) { return new(ClearInputOutcome.Refused, "the host is typing or stopping; try again in a moment"); }
            try { return clear(request.Id, text => Rung(request.Id, text), request.Confirm); }
            catch (Exception e) { log($"input clear failed: {e.GetType().Name}"); return new(ClearInputOutcome.Failed, "the host could not clear the input box"); }
            finally { gate.DoneTyping(); }
        }
        finally { gate.Release(request.Id, claim); }
    }
}
