using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// Settings > Fleet flags (#6873 slice 2): the person sets messaging and relay through this host's person-only fleet.flags.set (the app is
// the uncredentialed caller), and each host's row is what that host's own hello says it reads and enforces (machine.fleetFlags), never
// what was sent. Anything not plainly on shows off.
public sealed class FleetFlagsModel(HostConnection host)
{
    // Every machine the app shows, this one included: its name, its host's last hello and whether that host is connected now.
    public Func<IEnumerable<(string Name, MachineInfo? Machine, bool Live)>> Hosts { get; set; } = () => [];
    // What this machine's host reads now; the switches start from it.
    public FleetFlagsRead? Here => host.State == LinkState.Connected ? host.Hello?.Machine.FleetFlags : null;
    public string? Notice { get; private set; }

    // #7700 (Battery B5): raised on the UI thread when a host's link, hello or presence changed, so the shown section redraws then
    // rather than on a timer that wakes to find nothing new.
    public event Action? Changed;

    // Every machine the app shows (MainViewModel), followed as it changes.
    public void Follow(MainViewModel main)
    {
        Hosts = () => main.AllMachines.Select(m => (m.Name, m.Host.Hello?.Machine, !m.Offline && m.Host.State == LinkState.Connected));
        main.MachinesUpdated += () => Changed?.Invoke();
    }

    public IReadOnlyList<string> Rows => [.. Hosts().Select(h => $"{h.Name}: {Text(h.Machine?.FleetFlags)}{(h.Live ? "" : " - not connected, last said")}")];

    static string Text(FleetFlagsRead? read) => read switch
    {
        null => "does not say what it reads (a host from before this setting)",
        { State: "unreadable" } => "messaging off, relay off (its record is unreadable, so both are off until a valid one is set)",
        _ => $"messaging {On(read.MessagingOn)}, relay {On(read.RelayOn)} ("
            + (read.State == "unset" ? "never set" : $"version {read.Version}, set by {read.Origin?[..Math.Min(8, read.Origin.Length)]}") + ")",
    };

    static string On(bool on) => on ? "on" : "off";

    public async Task SetAsync(bool messaging, bool relay)
    {
        Notice = null;
        try
        {
            var reply = await host.CallAsync(FleetFlagsRead.SetOp, new { messaging = On(messaging), relay = On(relay) });
            Notice = $"Set as version {reply.GetProperty("version").GetInt64()}. Each host below says what it reads once it has it.";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException or HostErrorException or KeyNotFoundException or FormatException)
        { Notice = e.Message; }
    }
}
