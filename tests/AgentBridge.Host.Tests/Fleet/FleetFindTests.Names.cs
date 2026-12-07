using System.Collections.Immutable;
using AgentBridge.Host.Fleet;
using Xunit;

public sealed partial class FleetFindTests
{
    [Fact]
    public void Name_index_replaces_renamed_removed_and_resumed_roster_rows_without_hiding_duplicates()
    {
        var row = new FleetSession(Node, "Shared", "idle", Started, SessionId: Uuid);
        var other = row with { Node = "agent_bridge_fedcba0987654321", SessionId = null };
        var rows = ImmutableList.Create(row, other);
        Assert.Equal([row, other], FleetSessionIndex.FindName(rows, "Shared"));
        Assert.Empty(FleetSessionIndex.FindName(rows, "shared"));
        var renamed = row with { Name = "Renamed" };
        var changed = rows.Replace(row, renamed);
        Assert.Equal([other], FleetSessionIndex.FindName(changed, "Shared"));
        Assert.Equal([renamed], FleetSessionIndex.FindName(changed, "Renamed"));
        var ended = changed.Remove(renamed);
        Assert.Empty(FleetSessionIndex.FindName(ended, "Renamed"));
        Assert.Equal([renamed], FleetSessionIndex.FindName(ended.Add(renamed), "Renamed"));
        Assert.Equal([row, other], FleetSessionIndex.FindName(rows, "Shared"));
        var mutable = new List<FleetSession> { row };
        Assert.Equal([row], FleetSessionIndex.FindName(mutable, "Shared"));
        mutable[0] = renamed;
        Assert.Empty(FleetSessionIndex.FindName(mutable, "Shared"));
        mutable.Clear();
        Assert.Empty(FleetSessionIndex.FindName(mutable, "Renamed"));
    }
}
