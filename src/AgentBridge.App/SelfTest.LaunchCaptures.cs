using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

// The Launch page gallery's before-change baseline (#7717 L5a): the states the current app can draw
// from the demo's fake machines, named as the PWA's (pwa/test/renders/launch.render.mjs,
// launch-current-<state>), each in Light and Dark and each with a check that it is what it says.
// Pictures, not a pixel gate. The busy state is CheckResumeHeld's .launch-resume-held pictures.
// States the current app cannot draw here are listed in docs/app-windows.md (Launch page gallery).
static partial class SelfTest
{
    static async Task CaptureLaunchState(MainWindow window, string outFile, string state)
    {
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            window.RootElement.RequestedTheme = theme;
            await Task.Delay(400);
            await Picture(window.RootElement, Path.ChangeExtension(outFile, $".launch-current-{state}.{theme.ToString().ToLowerInvariant()}.png"));
        }
        window.RootElement.RequestedTheme = ElementTheme.Default;
    }

    // The other machine leaves the relay's presence: kept, offline, and shown read-only when chosen.
    static async Task CaptureLaunchOfflineMachine(MainWindow window, MainViewModel main, LaunchViewModel launch, DemoFleetLink link, Action<bool, string> check, string outFile)
    {
        window.ShowPage("launch");
        var was = launch.SelectedMachine;
        try
        {
            link.SetPresent(false);
            var away = await Until(() => main.AllMachines.Any(m => !m.IsLocal && m.Offline), TimeSpan.FromSeconds(10));
            launch.SelectedMachine = launch.Machines.FirstOrDefault(c => main.MachineOf(c.Value) is { IsLocal: false });
            var shown = away && await Until(() => launch.Title.StartsWith("Waiting on ", StringComparison.Ordinal) && !launch.ShowForm, TimeSpan.FromSeconds(10));
            check(shown, $"captures the Launch page with the other machine offline, chosen ({launch.Title})");
            if (shown) { await CaptureLaunchState(window, outFile, "offline-machine"); }
        }
        finally
        {
            link.SetPresent(true);
            if (was is not null) { launch.SelectedMachine = launch.Machines.FirstOrDefault(c => c.Value == was.Value); }
            check(await Until(() => !main.AllMachines.Any(m => m.Offline) && launch.Machines.Count == 2 && launch.ShowForm, TimeSpan.FromSeconds(15)),
                "offers both machines again once the other is back");
        }
    }
}