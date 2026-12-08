using System.Text.Json;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// session.endself (#2908): a session ends only itself, from its own running process, never as a lead, and only once this
// host's audit shows a report it sent was delivered (the relay request id on the agent.send terminal row). The stop is the
// audited session.stop, intent row first, with the agent as its actor. Refusals are outcomes, never thrown.
public static class EndSelfCommand
{
    public const string Op = "session.endself";

    internal static async Task<object> HandleAsync(SessionService sessions, AgentCredentials credentials, AgentCredential held, JsonElement data, AgentAuditLog? audit)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
            || data.EnumerateObject().Any(p => p.Name is not ("request" or "receipt" or "session" or "confirm") || p.Value.ValueKind != JsonValueKind.String))
        { return Refused("session.endself takes only request, receipt, session and confirm"); }
        string? request, receipt, session, confirm;
        // A lone surrogate is valid JSON but not a string; GetString throws on it.
        try { (request, receipt, session, confirm) = (Text("request"), Text("receipt"), Text("session"), Text("confirm")); }
        catch (InvalidOperationException) { return Refused("session.endself values must be valid strings"); }
        string? Text(string name) => data.TryGetProperty(name, out var v) ? v.GetString() : null;
        if (!AgentLiteSender.ValidRequest(request) || !AgentLiteSender.ValidRequest(receipt))
        { return Refused("session.endself needs request and receipt UUIDs"); }
        if (session is not null && session != held.Session)
        { return Refused("spoofed: a session may end only itself"); }
        if (!credentials.IsLive(held)) { return Refused("the credential is no longer live"); }
        if (sessions.ProcessOf(held.Session) is not { StartedAt: { } started } process || process.Id != held.RootPid || started != held.RootStartUtc)
        { return Refused("the credential is not this session's running process"); }
        if (sessions.IsLead(held.Session)) { return Refused("a lead does not end itself; its lead or the person ends it"); }
        if (audit is null) { return Refused("the stop audit is unavailable"); }
        // Only anchored, never-adopted history proves a delivery: unanchored or adopted rows could have been written by anyone.
        bool anchored = false, adopted = false;
        var (rows, complete) = GateAuditProjection.Load(audit.Profile, boundary: (_, unproven) => (anchored, adopted) = (true, unproven));
        var principal = credentials.PrincipalOf(held);
        if (!complete || !anchored || adopted || !rows.Any(row => row.Action == LiteAgentSend.Op && row.Outcome == "delivered" && row.Principal == principal && row.Relay == receipt))
        { return Refused("no delivered report from this session matches the receipt"); }
        // A session asking to end is mid-turn, so a first press may come back confirm; the second press sends that token.
        var stop = new StopRequest { Id = held.Session, Request = request!, Confirm = confirm };
        if (Stops.Check(stop) is { } invalid) { return Refused(invalid); }
        // The checks above are rechecked just before the side effect, so a revoke, restart or lead record in between ends nothing.
        var result = await sessions.EndSelfAsync(stop, principal, audit, (pid, at) => pid == held.RootPid && at == held.RootStartUtc
            && credentials.IsLive(held) && !sessions.IsLead(held.Session));
        return new EndSelfResult(result.Outcome.ToString().ToLowerInvariant(), result.Reason) { Confirm = result.Confirm, ConfirmSeconds = result.ConfirmSeconds };
    }

    static EndSelfResult Refused(string why) => new("refused", why);
}

public sealed record EndSelfResult(string Outcome, string? Reason = null)
{
    public string? Confirm { get; init; }
    public int? ConfirmSeconds { get; init; }
}
