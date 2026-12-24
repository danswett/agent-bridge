using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

static partial class SelfTest
{
    // The Launch page's approved states (#7717; ui.md §6.15), drawn in Light and Dark: More options closed with what differs named
    // beside it, open, and each outcome the status line can show but started (.launched.png is that one). The demo host gives each
    // launch its outcome (DemoHost.NextLaunch), so every line comes from a real request.
    static async Task CaptureLaunchGallery(MainWindow window, LaunchViewModel launch, DemoHost remote, Action<bool, string> check, string outFile)
    {
        window.ShowPage("launch");
        launch.SelectedMachine = launch.Machines.FirstOrDefault(m => m.Value == DemoHost.RemoteId);
        await Until(() => launch.Title.EndsWith(remote.MachineName, StringComparison.Ordinal) && launch.ShowForm, TimeSpan.FromSeconds(10));
        launch.Agent = launch.Agents.FirstOrDefault(a => a.Value == "copilot") ?? launch.Agent;
        var wasOpen = launch.MoreOpen;
        try
        {
            launch.Permissions = launch.PermissionChoices.First(p => p.Value == LaunchProtocol.Ask);
            launch.MoreOpen = false;
            var summary = ById<TextBlock>(window.RootElement, "LaunchMoreSummary");
            await Until(() => Visible(summary), TimeSpan.FromSeconds(5));
            check(Visible(summary) && summary!.Text.Contains("Ask permission", StringComparison.Ordinal),
                $"names a choice that differs from the default beside the closed More options ({summary?.Text})");
            await CaptureLaunchState(window, outFile, "more-closed");

            launch.MoreOpen = true;
            // The Expander builds its content on first open, so find Resume again until it's there.
            ComboBox? resume = null;
            await Until(() => Visible(resume = ById<ComboBox>(window.RootElement, "LaunchResume")) && !Visible(summary), TimeSpan.FromSeconds(5));
            check(Visible(resume) && !Visible(summary), $"opens More options at Resume and drops the line beside it (resume {(resume is null ? "missing" : Visible(resume) ? "shown" : "hidden")}, summary {(Visible(summary) ? "shown" : "hidden")})");
            await CaptureLaunchState(window, outFile, "more-open");
            launch.MoreOpen = false;
            launch.Permissions = launch.PermissionChoices.First(p => p.Value == LaunchProtocol.AllowAll);

            foreach (var (state, outcome, reason) in new[]
            {
                ("refused", new LaunchResult(LaunchOutcome.Refused, "that workspace is not on this machine"), "Not launched: "),
                ("busy", new LaunchResult(LaunchOutcome.Busy, "another session is still starting"), "Try again in a moment."),
                ("unconfirmed", new LaunchResult(LaunchOutcome.Unconfirmed, "the agent did not say it started"), "Not confirmed whether the session started"),
            })
            {
                remote.NextLaunch = outcome;
                launch.Prompt = "Draw the gallery";
                launch.Launch();
                var line = ById<TextBlock>(window.RootElement, "LaunchStatus");
                var shown = await Until(() => launch.State == state && line is { ActualHeight: > 0 } && line.Text.Contains(reason, StringComparison.Ordinal), TimeSpan.FromSeconds(10));
                check(shown, $"draws a {state} launch's line on the Launch page ({launch.State}: {launch.StatusText}{(launch.Problem.Length > 0 ? $" | {launch.Problem}" : "")})");
                await CaptureLaunchState(window, outFile, state);
            }
        }
        finally
        {
            remote.NextLaunch = null;
            launch.Prompt = "";
            launch.Permissions = launch.PermissionChoices.First(p => p.Value == LaunchProtocol.AllowAll);
            launch.MoreOpen = wasOpen;
        }
    }

    static async Task CaptureLaunchState(MainWindow window, string outFile, string state)
    {
        foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
        {
            window.RootElement.RequestedTheme = theme;
            await Task.Delay(400);
            await Picture(window.RootElement, Path.ChangeExtension(outFile, $".launch-{state}.{theme.ToString().ToLowerInvariant()}.png"));
        }
        window.RootElement.RequestedTheme = ElementTheme.Default;
    }
}
