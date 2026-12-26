using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// #9062 B2d: an explicit claim or release of a committed assignment (roster-anchor.md B2). A session changes only its own
// activation's, found by its credential's proven process and never minted here; the person names any session and writes as
// the person, to the saved activation of the process that session runs now (processOf). Anyone else, or an activation this
// host never saved for that exact process, is refused with the reason and nothing is written.
public sealed class FleetAssign(AgentCredentials? credentials, FleetActivations? activations, FleetAssignments? assignments,
    Func<AgentCredential, SessionProcess>? incarnation = null, AgentAuditLog? audit = null, Func<string, SessionProcess?>? processOf = null)
{
    public const string Op = "fleet.assign";

    public object Handle(IProtocolChannel channel, JsonElement data, bool person = false)
    {
        credentials?.CheckScriptOperation(channel, Op);
        if (activations is null || assignments is null) { throw Refused($"{Op} isn't available on this host"); }
        var (claim, session, assignment) = Parse(data);
        string activation, by;
        if (person)
        {
            if (session is null) { throw Refused($"{Op}: a person names the session (session)"); }
            // Its current process, exactly: a run-only activation (unknown start) or a process not yet saved never reaches its predecessor.
            activation = (processOf?.Invoke(session) is { } current ? activations.Current(session, current) : null)
                ?? throw Refused($"{Op}: session {session} has no activation on this host for its current process; nothing was written");
            by = FleetAssignments.Person;
        }
        else
        {
            if (credentials?.Of(channel) is not { Kind: "session" } caller)
            { throw Refused($"{Op} is for a session's own agent connection or the person in the app or at the host command line"); }
            var scopes = AgentProtocol.Scopes.ToList();
            if (scopes.IndexOf(caller.Scope) < scopes.IndexOf(AgentProtocol.ScopeReadReply))
            { throw Refused($"{Op}: this agent's credential has scope '{caller.Scope}'; it needs at least '{AgentProtocol.ScopeReadReply}'"); }
            if (session is not null && session != caller.Session) { throw Refused($"{Op}: a session changes only its own assignment"); }
            session = caller.Session;
            var process = incarnation?.Invoke(caller) ?? new SessionProcess(caller.RootPid, caller.RootStartUtc);
            activation = activations.Current(session, process) ?? throw Refused($"{Op}: session {session} has no activation on this host for its process; nothing was written");
            by = activation;
            LocalApi.AuditAgentAction(credentials, caller, Op, "fleet", "attempted", audit);
        }
        AssignmentWrite written;
        try { written = claim ? assignments.Claim(activation, assignment!, by) : assignments.Release(activation, by); }
        // Loaded but not saved (locked, disk full): the same refusal as an unusable store; nothing was kept.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Refused($"{Op}: the assignment store is unusable; nothing was written"); }
        catch (ArgumentException) { throw Refused($"{Op}: an assignment holds ids only (a project, an owner/name repository, at most {LaunchProtocol.MaxAssignmentReferences} work item and PR numbers)"); }
        return written switch
        {
            AssignmentWrite.Written => new { action = claim ? "claim" : "release", session },
            AssignmentWrite.Unusable => throw Refused($"{Op}: the assignment store is unusable; nothing was written"),
            _ => throw Refused($"{Op}: {written}; nothing was written"),
        };
    }

    static (bool Claim, string? Session, FleetAssignment? Assignment) Parse(JsonElement data)
    {
        var bad = Refused($"{Op} needs action claim with an assignment, or action release, and optionally the session");
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name is not ("action" or "session" or "assignment"))
            || data.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != data.EnumerateObject().Count()) { throw bad; }
        var action = data.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        string? session = null;
        if (data.TryGetProperty("session", out var s))
        {
            if (s.ValueKind != JsonValueKind.String || s.GetString() is not { Length: > 0 and <= 128 } id) { throw bad; }
            session = id;
        }
        var has = data.TryGetProperty("assignment", out var given) && given.ValueKind != JsonValueKind.Null;
        if (!(action == "claim" && has || action == "release" && !has)) { throw bad; }
        if (!has) { return (false, session, null); }
        LaunchAssignment? parsed;
        try { parsed = given.ValueKind == JsonValueKind.Object ? given.Deserialize<LaunchAssignment>(Strict) : null; }
        catch (JsonException) { parsed = null; }
        return (true, session, new FleetAssignment(parsed?.Project ?? "", parsed?.Repository ?? "", [.. parsed?.WorkItems ?? []], [.. parsed?.Prs ?? []]));
    }

    // #9672 review: an unknown or repeated assignment member is refused, never dropped or last-wins.
    static readonly JsonSerializerOptions Strict = new(ProtocolJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false };

    static InvalidOperationException Refused(string why) => new("refused: " + why);
}
