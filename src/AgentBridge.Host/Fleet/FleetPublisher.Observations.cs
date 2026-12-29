using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    sealed record CapturedFields(string State, bool Form, DateTimeOffset Since, string? Name, string? SessionRole,
        string? DisplayRole, SessionProcess? Process, RosterFieldObservedAt ObservedAt);
    readonly Dictionary<string, CapturedFields> observations = new(StringComparer.Ordinal);

    Dictionary<string, CapturedFields> CaptureFields(IEnumerable<(Session Session, string State, bool Form, DateTimeOffset Since)> sessions, bool withSessionRole, bool withDisplayRole)
    {
        var at = clock.GetUtcNow();
        var captured = new Dictionary<string, CapturedFields>(StringComparer.Ordinal);
        foreach (var (s, state, form, since) in sessions)
        {
            var process = source.ProcessOf(s.Id);
            // No fleet name: the title a person gave the session, so it is found by that name (owner P0, Dec 13 19:05).
            var displayName = FleetNames.Published(name?.Invoke(s.Id), s.NamedTitle);
            var role = withSessionRole ? SessionRoles.Known(sessionRole?.Invoke(s.Id, process)) : null;
            var display = withDisplayRole ? DisplayRoles.Known(displayRole?.Invoke(s.Id, process)) : null;
            var old = observations.TryGetValue(s.Id, out var previous) && previous.Process == process ? previous : null;
            var observed = new RosterFieldObservedAt(
                old is not null && old.State == state && old.Form == form && old.Since == since ? old.ObservedAt.State : at,
                displayName is null ? null : old?.Name == displayName ? old.ObservedAt.Name : at,
                role is null ? null : old?.SessionRole == role ? old.ObservedAt.SessionRole : at,
                display is null ? null : old?.DisplayRole == display ? old.ObservedAt.DisplayRole : at);
            captured.Add(s.Id, new(state, form, since, displayName, role, display, process, observed));
        }
        // Retain at most the bounded publication; absent rows and changed executions cannot inherit observations.
        observations.Clear();
        foreach (var (id, fields) in captured) { observations.Add(id, fields); }
        return captured;
    }

    // Widened observations (rosterFieldObservedAtV2, Decision 1): every catalog member this publish re-read is stamped with the
    // publish time, while `since` stays the time the value last changed. Stamped only on what is sent, never on the compared
    // content, so it adds no republish. A member the host could not re-read is absent, so its stamp is too. stopIntent comes from a
    // cached journal reading, so it carries the time that reading was verified.
    static JsonElement Stamped(JsonElement row, string stamp, string? stopIntentStamp)
    {
        var fields = JsonObject.Create(row)!;
        var stamps = new JsonObject();
        foreach (var (member, _) in fields) { if (RosterFieldObservedAt.Stampable(member)) { stamps[member] = member == "stopIntent" && stopIntentStamp is not null ? stopIntentStamp : stamp; } }
        fields["fieldObservedAt"] = stamps;
        return JsonSerializer.SerializeToElement(fields, ProtocolJson.Options);
    }
}
