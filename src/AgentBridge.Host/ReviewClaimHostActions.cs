using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed class ReviewClaimHostActions(HttpClient http, Func<AgentCredential> caller,
    Func<AgentCredential, JsonElement, Task<LaunchResult>> launch, string folder) : IReviewClaimActions
{
    public const string Principal = "review-sweeper";
    public IRoleSeatClient? Seats { get; set; }
    public IScopedFleetRoster? Roster { get; set; }
    // Built after the sweeper starts (the lite sender comes later in host startup), so set once it exists.
    public ILiteSender? Sender { get; set; }
    public Action<string>? Log { get; set; }

    public bool RelaunchOff => HostSettings.Load(folder) is not ({ Agents.ReviewRelaunchWorkspace: not null }, null);

    public Task<string?> HeadAsync(ReviewClaimSweeper.Claim claim, CancellationToken ct) => ReviewClaimSweeper.LiveHeadAsync(http, claim, ct);

    public Task<string?> RelaunchAsync(ReviewClaimSweeper.Claim claim, string prompt, CancellationToken ct)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.Agents.ReviewRelaunchWorkspace is not { } workspace) { return Task.FromResult<string?>(null); }
        var (roles, rolesProblem) = FleetRoleCatalog.Current(folder);
        if (rolesProblem is not null || roles.FirstOrDefault(r => r.Name == "reader-" + claim.Family) is not { Agent: { } agent } role)
        { return Task.FromResult<string?>(null); }
        var model = role.Models[0];
        var (composed, tooLong) = FleetRoleCatalog.WithBrief(new FleetRoleLaunch(model.Model, model.Effort, model.Context, role.Kind, role.Brief), prompt);
        if (tooLong is not null) { return Task.FromResult<string?>(null); }
        return Launch();

        async Task<string?> Launch()
        {
            var body = new JsonObject { ["request"] = Guid.NewGuid().ToString("D"), ["agent"] = agent, ["workspace"] = workspace, ["model"] = model.Model };
            if (model.Effort is not null) { body["effort"] = model.Effort; }
            if (model.Context is not null) { body["context"] = model.Context; }
            body["displayRole"] = role.Kind;
            body["permissions"] = LaunchProtocol.Ask;
            body["prompt"] = composed;
            body["claim"] = claim.Key;
            var result = await launch(caller(), JsonSerializer.SerializeToElement(body));
            return result.Outcome == LaunchOutcome.Started ? result.Session : null;
        }
    }

    public Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct) => Task.FromResult(false);
}
