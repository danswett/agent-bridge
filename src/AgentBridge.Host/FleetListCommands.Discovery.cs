using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public static partial class FleetListCommands
{
    sealed record Options(string? DisplayRole, string? State, bool Json);
    sealed record DiscoveryCandidate(string Node, string State, string DisplayRole,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Wait = null);

    static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.ElementAtOrDefault(0) != "fleet" || args.ElementAtOrDefault(1) != "list") { return null; }
        string? role = null, state = null;
        var json = false;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] == "--json" && !json) { json = true; }
            else if (args[i] == "--display-role" && role is null && i + 1 < args.Count) { role = args[++i]; }
            else if (args[i] == "--state" && state is null && i + 1 < args.Count) { state = args[++i]; }
            else { return null; }
        }
        return role is not null && DisplayRoles.Known(role) is null
            || state is not null && (role is null || !FleetDiscoveryIndex.IsState(state)) ? null : new(role, state, json);
    }

    static void WriteDiscovery(JsonElement reply, Options options, TextWriter output)
    {
        if (SessionsFindCommands.Text(reply, "result") != "candidates")
        { throw new InvalidDataException("display-role discovery requires candidates, never a routing result"); }
        var fleetScope = SessionsFindCommands.Text(reply, "fleetScope");
        var candidates = new List<DiscoveryCandidate>();
        foreach (var row in reply.GetProperty("candidates").EnumerateArray())
        {
            var node = SessionsFindCommands.Text(row, "node");
            var state = SessionsFindCommands.Text(row, "state");
            var role = SessionsFindCommands.Text(row, "displayRole");
            // The awaitingAnswer filter is an alias for a form wait (Decision 4); a wait must be the closed shape.
            var wait = RosterWait.Read(row);
            if (node.Length != 29 || !FleetSessionMatch.IsId(node) || !FleetDiscoveryIndex.IsState(state)
                || row.TryGetProperty(RosterWait.Member, out _) && wait is null
                || role != options.DisplayRole || options.State is not null && state != options.State
                    && !(options.State == RegistrySessionStates.AwaitingAnswer && wait?.Kind == RosterWait.Form)
                || row.TryGetProperty("name", out var name) && name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            { throw new InvalidDataException("invalid display-role discovery candidate"); }
            candidates.Add(new(node, state, role, Name(row), wait is null ? null : row.GetProperty(RosterWait.Member).Clone()));
        }
        var machines = new List<JsonElement>();
        foreach (var machine in reply.GetProperty("machines").EnumerateArray())
        {
            ValidateMachine(machine);
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in machine.EnumerateObject().Where(p => p.Name is "machine" or "state" or "machineName" or "lastSeen" or "complete" or "health"))
            {
                if (!fields.TryAdd(property.Name, property.Value.Clone()))
                { throw new InvalidDataException("duplicate discovery machine field"); }
            }
            machines.Add(JsonSerializer.SerializeToElement(fields));
        }
        if (options.Json)
        { output.WriteLine(JsonSerializer.Serialize(new { result = "candidates", fleetScope, candidates, machines }, ProtocolJson.Options)); }
        else
        {
            output.WriteLine("candidates");
            foreach (var machine in machines)
            { output.WriteLine($"{SessionsFindCommands.Text(machine, "machine")}\t{Label(machine)}\t{SessionsFindCommands.Text(machine, "state")}\tcomplete={machine.GetProperty("complete").GetBoolean().ToString().ToLowerInvariant()}"); }
            foreach (var row in candidates)
            {
                var state = row.Wait is { } wait ? $"{row.State}({wait.GetProperty("kind").GetString()})" : row.State;
                output.WriteLine($"{row.Node}\t{state}\t{row.DisplayRole}\t{row.Name}");
            }
        }
    }
}
