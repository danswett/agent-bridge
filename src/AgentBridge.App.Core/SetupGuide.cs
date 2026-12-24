using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public enum SetupStepState { Done, Next, Waiting, Yours, Optional }

public sealed record SetupStep(string Id, string Title, SetupStepState State, string Detail, int Position = 0, int Total = 0)
{
    public string Mark => State switch
    {
        SetupStepState.Done => "Done",
        SetupStepState.Next => "Next",
        SetupStepState.Yours => "Yours to check",
        SetupStepState.Optional => "Optional",
        _ => "Later",
    };
    public string Line => $"{Title} · {Mark} · {Detail}";
    public string AccessibleName => $"{Mark}, step {Position} of {Total}, {Title}. {Detail}";
    // A settled instruction is not Finish evidence; SetupReadiness owns that gate.
    public bool Settled => State is SetupStepState.Done or SetupStepState.Yours or SetupStepState.Optional;
}

// Read-only instructions over the selected configuration and current host evidence.
// Opening CLI sign-in never proves access; Settings keeps that as the person's own step.
public static class SetupGuide
{
    public static IReadOnlyList<SetupStep> Steps(bool hostRunning, IReadOnlyList<AgentReadinessRow> agents, bool signedIn,
        IReadOnlyList<AgentVerificationReport>? verifications = null, SetupSelection? selection = null,
        DateTimeOffset? now = null, string? unavailable = null)
    {
        selection ??= new([.. agents.Where(a => a.IsInstalled).Select(a => a.Id)]);
        var chosen = agents.Where(a => selection.Agents.Contains(a.Id, StringComparer.Ordinal)).ToList();
        var installed = chosen.Where(a => a.IsInstalled).ToList();
        var toSetUp = installed.Where(a => a.NeedsHookSetup && (a.ShowSetUp || a.Offered)).ToList();
        var allInstalled = selection.Agents.Count > 0 && selection.Agents.All(id => installed.Any(a => a.Id == id));
        var connected = allInstalled && installed.All(a => a.Setup == HookSetup.Completed || a.HooksWorking);
        var readiness = SetupReadinessReducer.Reduce(selection, hostRunning, agents, verifications ?? [], now ?? DateTimeOffset.UtcNow, unavailable);
        var verificationDetail = string.Join(" ", readiness.Checks.Where(c => c.Selected && c.Id != "host").Select(c => $"{c.State}: {c.Detail}"));

        var steps = new List<(string Id, string Title, bool Done, string Todo, string Done_)>
        {
            ("bridge", "Start the bridge", hostRunning, "Settings can't reach this machine's bridge yet; wait a moment or choose Start under This machine.", "Running"),
            ("install", "Install an agent's CLI", allInstalled,
                agents.Any(a => a.ShowInstall) ? "Choose Install CLI on one of the agents below." : "Install Copilot CLI, Claude Code or Codex on this machine, then Check agents again.",
                $"{Names(installed)} found"),
            ("hooks", "Connect its hooks", connected,
                toSetUp.Count > 0 ? $"Choose {Verbs(toSetUp)} below. {Product.Name} adds only its own hooks." : installed.Count > 0 ? "The row below says why its hooks can't be changed from here." : "Needs an installed agent first.",
                "Set up"),
        };

        var result = new List<SetupStep>();
        var nextTaken = false;
        foreach (var (id, title, done, todo, doneText) in steps)
        {
            if (done) { result.Add(new(id, title, SetupStepState.Done, doneText)); }
            else if (!nextTaken) { nextTaken = true; result.Add(new(id, title, SetupStepState.Next, todo)); }
            else { result.Add(new(id, title, SetupStepState.Waiting, todo)); }
        }

        // Copilot first: it is the agent most testers use. Sign in opens the CLI's own login; Settings never sees the result.
        var signInRow = installed.Where(a => a.ShowSignIn).OrderBy(a => a.Id == "copilot" ? 0 : 1).FirstOrDefault();
        result.Add(new("cli-signin", "Sign in to the CLI itself", SetupStepState.Yours,
            signInRow is null ? "Open the CLI once in a terminal and sign in if it asks. Settings can't see this yet."
                : $"Choose Sign in on the {signInRow.Label} row below and finish in the window it opens. Settings can't see this yet."));
        result.Add(new("launch-folder", "Set up the launch folder", SetupStepState.Yours,
            "Choose Set up launch folder below, then answer Copilot's own folder-trust question on Launch. Workspace and device approvals are separate."));
        result.Add(readiness.AgentsVerified
            ? new("session", "Verify selected agents", SetupStepState.Done, "Every selected agent passed a fresh new-session test.")
            : new("session", "Verify selected agents", nextTaken ? SetupStepState.Waiting : SetupStepState.Next,
                verificationDetail.Length > 0 ? verificationDetail : "Select an agent, then explicitly confirm its new-session test below."));
        result.Add(new("account", readiness.LocalOnly ? $"Sign in to {Product.Name} for your phone" : "Verify selected remote paths",
            readiness.LocalOnly ? signedIn ? SetupStepState.Done : SetupStepState.Optional
                : nextTaken || !readiness.AgentsVerified ? SetupStepState.Waiting : SetupStepState.Next,
            (signedIn ? "Signed in. " : "Use Sign in below for another device. ")
            + (readiness.LocalOnly ? "Local-only setup; relay and phone are not selected or verified."
                : string.Join(" ", readiness.Checks.Where(c => c.Selected && c.Id is "relay" or "phone").Select(c => c.Detail)))));
        return [.. result.Select((s, i) => s with { Position = i + 1, Total = result.Count })];
    }

    static string Names(IEnumerable<AgentReadinessRow> rows) => string.Join(", ", rows.Select(r => r.Label));
    static string Verbs(IEnumerable<AgentReadinessRow> rows) => string.Join(", ", rows.Select(r => $"{r.SetUpVerb} on {r.Label}"));
}
