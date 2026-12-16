using WireLoad = AgentBridge.Protocol.MachineLoad;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Load;

// The machine's health band for the roster (#4974; owner and Chief S54, Dec 15): one word and the measurement state, never a figure (the
// figures stay on the end-to-end load channel). Full: available memory under 10% or commit charge over 95%. Tight: available memory
// under 20% or CPU over 85%. Not measured when the load is stale or unavailable. A figure past a threshold sets Tight or Full even when
// another was not read (a measured overload is never hidden); Healthy needs memory to have been read.
public static class LoadBand
{
    public static (string Band, string State) Of(WireLoad load)
    {
        var state = State(load.State);
        if (load.State is MachineLoadState.Stale or MachineLoadState.Unavailable) { return (HealthBand.NotMeasured, state); }
        var memory = load.Memory;
        double? available = memory?.TotalBytes is long total && total > 0 && memory.AvailableBytes is long free && free <= total ? (double)free / total : null;
        var committed = memory?.CommittedPercent;
        if (available < 0.10 || committed > 95) { return (HealthBand.Full, state); }
        if (available < 0.20 || load.Cpu?.Percent > 85) { return (HealthBand.Tight, state); }
        return (available is null ? HealthBand.NotMeasured : HealthBand.Healthy, state);
    }

    static string State(MachineLoadState state) => state switch
    {
        MachineLoadState.Fresh => "fresh",
        MachineLoadState.Partial => "partial",
        MachineLoadState.Stale => "stale",
        _ => "unavailable",
    };
}
