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
            var displayName = name?.Invoke(s.Id)?.Trim();
            displayName = displayName is not null && FleetNames.IsValidName(displayName) ? displayName : null;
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
}
