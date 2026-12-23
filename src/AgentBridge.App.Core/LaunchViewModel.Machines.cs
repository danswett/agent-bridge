using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// Launch's Machine picker (ui.md §6.15 rule 2, #7710), the same in the PWA (launch-view.js): every
// machine of the account, named even when it is the only one. This machine first; then the others
// that can launch now, by name; then those offline or unable to, by name (case-insensitive, then
// id), each with its reason from what the app already holds, and disabled but for View only: that
// one is still picked to show a folder-trust question waiting there, read-only, as before. First
// place never makes this machine choosable. Nothing is asked of any machine to draw it. An entry of
// the relay's offline roster with no connection kept for it has the machine's own key, so one
// picked stays picked when its connection is let go (Fleet.OfflineKeep), with nothing to launch on.
public sealed partial class LaunchViewModel
{
    IReadOnlyList<Choice> MachineChoices()
    {
        var now = main.Time.GetUtcNow();
        var roster = main.OfflineMachines.ToDictionary(o => o.Id, StringComparer.Ordinal);
        var entries = main.AllMachines
            .Select(m => (Local: m.IsLocal, m.Name, m.Key, Choice: Entry(m, roster, now)))
            .Concat(roster.Values.Where(o => main.AllMachines.All(m => m.Key != o.Id))
                .Select(o => (Local: false, o.Name, Key: o.Id, Choice: new Choice(o.Id, o.Name, o.LastSeenText, Disabled: true))));
        return entries
            .OrderBy(e => e.Local ? 0 : e.Choice.Why is null ? 1 : 2)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => e.Choice).ToList();
    }

    static Choice Entry(Machine m, Dictionary<string, OfflineMachineViewModel> roster, DateTimeOffset now)
    {
        var why = Why(m, roster, now);
        return new(m.Key, m.IsLocal ? $"{m.Name} (this machine)" : m.Name, why, Disabled: why is not null and not "View only");
    }

    // Why the machine cannot take a launch now, or null. Never invented: an age only when known.
    static string? Why(Machine m, Dictionary<string, OfflineMachineViewModel> roster, DateTimeOffset now) =>
        m.Offline ? roster.TryGetValue(m.Key, out var o) ? o.LastSeenText : m.OfflineSince is { } since ? $"Offline \u00b7 last seen {Words.Ago(since, now)}" : "Offline"
        : m.Host.State != LinkState.Connected ? "Connecting"
        : m.Host.Can(LaunchProtocol.Capability) ? null
        : ReadOnly(m) is not null ? "View only"
        : "Can't take launches";
}
