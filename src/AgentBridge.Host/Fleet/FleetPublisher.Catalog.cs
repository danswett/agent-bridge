using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

public sealed partial class FleetPublisher
{
    readonly HashSet<string> invalidGroupsReported = new(StringComparer.Ordinal);

    // The relay refuses the whole record for one row member its catalog check refuses, and cannot strip a member from a signed
    // record. So each row runs the same catalog checks before signing, and a refused producer group is omitted from that row
    // alone (Decision 1, docs/design/roster-enrichment-decisions.md). The base row is never trimmed: a base member the relay
    // refuses is left as before (the relay refuses a record only if the row is among those sent, and failing here could stop a
    // machine's heartbeat over a row it never sends).
    static JsonElement Admissible(JsonElement row, ISet<string> omitted)
    {
        foreach (var check in RosterFieldCatalog.Checks)
        {
            if (check(row)) { continue; }
            var groups = RosterFieldCatalog.Fields.Where(f => f.Valid == check && f.Group.Capability is not null).Select(f => f.Group).Distinct().ToArray();
            // A check shared by groups (evidence and lane errors) tries each group alone first, so a bad lane error keeps the evidence.
            foreach (var trial in groups.Select(g => new[] { g }).Append(groups))
            {
                var members = RosterFieldCatalog.Fields.Where(f => trial.Contains(f.Group)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
                var trimmed = JsonObject.Create(row)!;
                foreach (var member in members) { trimmed.Remove(member); }
                var candidate = JsonSerializer.SerializeToElement(trimmed, ProtocolJson.Options);
                if (!check(candidate)) { continue; }
                row = candidate;
                omitted.UnionWith(trial.Select(g => g.Name));
                break;
            }
        }
        return row;
    }

    // Content-free and once per episode for each group; the screen proof keeps its existing line.
    void ReportOmittedGroups(IReadOnlySet<string> omitted)
    {
        foreach (var group in omitted.Except(invalidGroupsReported).Order(StringComparer.Ordinal))
        {
            log?.Invoke(group == RosterFieldCatalog.ScreenProof.Name ? "fleet screen proof: invalid proof omitted" : $"fleet {group}: invalid group omitted");
        }
        invalidGroupsReported.Clear();
        invalidGroupsReported.UnionWith(omitted);
    }
}
