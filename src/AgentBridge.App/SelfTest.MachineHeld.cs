using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace AgentBridge.App;

static partial class SelfTest
{
    // Resuming a session on a machine whose discovery is held (#1064; ui.md §6.6): the Launch page's status line
    // says the waiting form, not a refusal, and it is drawn in each look. The demo host holds the resume back.
    static async Task CheckResumeHeld(MainWindow window, LaunchViewModel launch, DemoHost remote, Action<bool, string> check, string outFile, bool contrast = false)
    {
        window.ShowPage("launch");
        launch.SelectedMachine = launch.Machines.FirstOrDefault(m => m.Value == DemoHost.RemoteId);
        await Until(() => launch.Title.EndsWith(remote.MachineName, StringComparison.Ordinal) && launch.Resumes.Count > 1, TimeSpan.FromSeconds(10));
        var wanted = $"{remote.MachineName} is still finding its sessions. Try Launch again in a moment.";
        remote.ResumeHeldReason = "an unrecognised copilot process (pid 4120)";
        try
        {
            // The Codex pick an earlier step left would not be this session's agent.
            launch.Agent = launch.Agents.FirstOrDefault(a => a.Value == "copilot") ?? launch.Agent;
            launch.Resume = launch.Resumes.FirstOrDefault(r => r.Value.Length > 0);
            launch.Prompt = "";
            launch.Launch();
            var said = await Until(() => launch.StatusText == wanted, TimeSpan.FromSeconds(10));
            check(said && launch.StatusTone == Tone.Progress, $"says a resume on a held machine waits for discovery, not that it was refused ({launch.StatusText}{(launch.Problem.Length > 0 ? $" | {launch.Problem}" : "")})");
            var line = ById<TextBlock>(window.RootElement, "LaunchStatus");
            check(line is { ActualHeight: > 0 } && line.Text == wanted, "draws that line on the Launch page");
            foreach (var theme in contrast ? new[] { ElementTheme.Default } : new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                window.RootElement.RequestedTheme = theme;
                await Task.Delay(400);
                await Picture(window.RootElement, Path.ChangeExtension(outFile, $".launch-resume-held.{(contrast ? "highcontrast" : theme.ToString().ToLowerInvariant())}.png"));
            }
            window.RootElement.RequestedTheme = ElementTheme.Default;
        }
        finally
        {
            remote.ResumeHeldReason = null;
            launch.Resume = launch.Resumes.FirstOrDefault(r => r.Value.Length == 0);
        }
    }
}
