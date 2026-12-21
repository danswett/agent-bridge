using AgentBridge.App.Core.FleetView;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// The demo's other machine's load (v1-machine-load.md), on its end-to-end channel as a host's: load.subscribe answers the record and
// SetLoad pushes it as load.update to the channels subscribed, so the Fleet card's figures and their states can be drawn and tested.
public sealed partial class DemoHost
{
    readonly List<IProtocolChannel> loadSubscribers = [];
    MachineLoad load = DemoLoad();

    public int LoadSubscribers { get { lock (gate) { return loadSubscribers.Count(c => c.IsOpen); } } }

    public static MachineLoad DemoLoad() => new()
    {
        State = MachineLoadState.Fresh,
        SampledAt = DateTimeOffset.UtcNow,
        AgeMs = 12_000,
        StaleAfterMs = 15_000,
        Cpu = new(38, 16),
        Memory = new(32L * 1024 * 1024 * 1024, (long)(9.1 * 1024 * 1024 * 1024), 61, 72),
        Sessions = [.. RemoteExamples().Select(s => new SessionLoad { Session = s.Id, State = SessionLoadState.Fresh, Processes = 11, WorkingSetBytes = 612L * 1024 * 1024 })],
    };

    object? Load(IProtocolChannel ch, string op)
    {
        lock (gate)
        {
            loadSubscribers.Remove(ch);
            if (op == FleetLoadWatch.Subscribe) { loadSubscribers.Add(ch); }
            return op == FleetLoadWatch.Subscribe ? load : new { };
        }
    }

    public async Task SetLoadAsync(MachineLoad next)
    {
        IProtocolChannel[] to;
        lock (gate)
        {
            load = next;
            to = [.. loadSubscribers.Where(c => c.IsOpen)];
        }
        foreach (var ch in to) { try { await ch.SendEventAsync(FleetLoadWatch.UpdateEvent, next); } catch (IOException) { } }
    }
}
