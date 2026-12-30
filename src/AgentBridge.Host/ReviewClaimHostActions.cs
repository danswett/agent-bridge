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
        var classLaunch = new FleetRoleLaunch(model.Model, model.Effort, model.Context, role.Kind, role.Brief, role.BriefRole);
        var (composed, tooLong) = FleetRoleCatalog.WithBrief(classLaunch, prompt);
        if (tooLong is not null) { return Task.FromResult<string?>(null); }
        // r5091685042 (Eng R8): a reader class's briefRole is composed as launch does, its provider from the claim's repository form
        // (owner/repo is GitHub, org/project/repo is ADO); an unrecognised form is refused and logged, never guessed.
        if (role.BriefRole is not null)
        {
            string? briefProblem = $"no provider for repository {claim.Repository}";
            if (claim.Repository.Split('/').Length switch { 2 => "github", 3 => "ado", _ => null } is { } provider)
            { (composed, _, briefProblem) = FleetLaunchCommands.LaunchBriefFor(role.Name, classLaunch, null, provider, false, composed, k => k); }
            if (briefProblem is not null) { Log?.Invoke($"review-claim relaunch not sent claim={claim.Key} reason={briefProblem}"); return Task.FromResult<string?>(null); }
        }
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

    // P2c: one send to the holder of agents.reviewClaims.escalateRole's seat, at its node, fenced by that seat. Never retried: a failure
    // is one log line with its reason, and the ledger has already recorded the escalation.
    public async Task<bool> EscalateAsync(ReviewClaimSweeper.Claim claim, string text, CancellationToken ct)
    {
        var reason = await SendAsync();
        if (reason is not null) { Log?.Invoke($"review-claim escalation not sent claim={claim.Key} reason={reason}"); }
        return reason is null;

        async Task<string?> SendAsync()
        {
            if (HostSettings.Load(folder) is not ({ Agents.ReviewEscalateRole: { } role }, null)) { return "no-role"; }
            if (Seats is null || Roster is null || Sender is null) { return "unwired"; }
            var stage = "seat";
            try
            {
                var seat = await Seats.ReadAsync(role, ct);
                if (seat.Error is not null) { return "seat-error"; }
                if (seat.HolderSessionId is not { } holder || !FleetSessionId.IsCanonical(holder) || seat.Epoch < 1) { return "no-holder"; }
                stage = "roster";
                var snapshot = await Roster.ReadForIdAsync(holder, null, ct);
                var (machine, row) = snapshot.Machines.SelectMany(m => m.Sessions.Select(s => (m, s))).FirstOrDefault(p => FleetSessionMatch.Matches(p.s, holder));
                if (row is null) { return "no-row"; }
                stage = "send";
                var sent = await Sender.SendAsync(caller(), new LiteSendInput(machine!.Id, row.Node, text) { Seat = new RoleSeatPut(seat.RoleId, seat.Epoch, holder) }, ct);
                return sent.Kind is LiteKind.Delivered or LiteKind.Queued or LiteKind.Pending ? null : "send-" + sent.Kind.ToString().ToLowerInvariant();
            }
            catch (Exception e) when (e is not OperationCanceledException) { return stage + "-error"; }
        }
    }
}
