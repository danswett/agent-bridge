using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Load;

namespace AgentBridge.Host;

public static class HostLoadSampling
{
    public static ProcessLoadSampler Create(HostSettings settings, ISessionSource source, IProcessTable table,
        TimeProvider? time = null, bool relay = true, bool watch = false)
    {
        var sampler = new ProcessLoadSampler(source, table, time);
        sampler.SetConsumerDemand(Demand(settings, relay, settings.HomeAssistant.Enabled, watch));
        return sampler;
    }

    // Five-second samples while something reads them: relay load sharing, the dashboard connector, or the R5 host health watch (#6579), whose
    // samples go stale after 30 seconds and would never see sustained high CPU at the idle minute cadence.
    public static bool Demand(HostSettings settings, bool relay, bool dashboard, bool watch) =>
        (relay && settings.LoadEnabled) || dashboard || watch;
}
