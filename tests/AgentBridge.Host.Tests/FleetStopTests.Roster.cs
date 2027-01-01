using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetStopTests
{
    sealed class TargetRoster : IScopedFleetRoster
    {
        internal IReadOnlyList<FleetMachine> Machines = [];
        internal int Reads;
        internal bool Unavailable;
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            // Batch rows read concurrently (one Task.Run each): a plain ++ lost one of two reads on CI (#10752).
            Interlocked.Increment(ref Reads);
            if (Unavailable) { throw new IOException("private fixture text"); }
            return Task.FromResult(new FleetRosterSnapshot("123", Machines));
        }
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
    }

    TargetRoster Roster(string problem = "none")
    {
        var row = new FleetSession("agent_bridge_" + id.Replace("-", "")[..16], null,
            problem == "ended" ? "ended" : "idle", started, SessionId: id)
        { Evidence = problem == "stale" ? SessionEvidence.Read(JsonSerializer.SerializeToElement(new { stale = true })) : null };
        return new()
        {
            Machines = [new FleetMachine(Device, true, problem is "missing" or "partial" ? [] : problem == "ambiguous" ? [row, row] : [row],
                Truncated: problem == "partial", Verified: problem != "unverified", HasRegistryRecord: true)
                { MessagingTrust = problem == "unverified" ? null : LiteFleetRoster.Trust }]
        };
    }

    async Task<(int Exit, JsonElement Json, string Error)> RosterCli(TargetRoster roster, bool batch = false, Guid? request = null,
        string[]? ids = null, string? session = null)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var selectors = batch ? (ids ?? [id]).SelectMany(s => new[] { "--session-id", s }).ToArray() : ["--session", session ?? id];
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", (request ?? Guid.NewGuid()).ToString(),
            "--grant", grant.Id.ToString(), .. selectors, "--json"], "unused", output, error, "fixture", Pipe(roster: roster));
        return (exit, JsonSerializer.Deserialize<JsonElement>(output.ToString()), error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_end_reads_its_target_from_the_roster_and_keeps_the_existing_grant_gate(bool batch)
    {
        Own();
        var roster = Roster();
        var result = await RosterCli(roster, batch);
        Assert.Equal(0, result.Exit);
        Assert.Equal((1, 1), (roster.Reads, injector.Calls));
        Assert.Empty(result.Error);
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, row => row.Action == FleetList.FindOp && row.Outcome == "attempted");
    }

    [Fact]
    public async Task An_unsupported_roster_platform_refuses_before_reading_or_stopping()
    {
        Own();
        var roster = Roster();
        var result = await Cli(Pipe(roster: roster, platformSupported: false));
        Assert.Equal(6, result.Exit);
        Assert.Equal("unavailable", result.Json.GetProperty("reason").GetString());
        Assert.Equal((0, 0), (roster.Reads, injector.Calls));
    }

    [Theory]
    [InlineData("ambiguous", "target-ambiguous")]
    [InlineData("ended", "target-not-found")]
    [InlineData("missing", "target-not-found")]
    [InlineData("partial", "roster-incomplete")]
    [InlineData("unverified", "peer-not-trusted")]
    public async Task An_unresolved_or_ended_roster_target_never_stops_or_claims_end_proof(string problem, string reason)
    {
        Own();
        var roster = Roster(problem);
        var result = await RosterCli(roster);
        Assert.Equal(5, result.Exit);
        Assert.Equal(("refused", reason), (result.Json.GetProperty("outcome").GetString(),
            result.Json.GetProperty("reason").GetString()));
        Assert.Contains("fleet end: " + FleetEndCommands.Hint(reason), result.Error);
        Assert.Equal((1, 0), (roster.Reads, injector.Calls));
    }

    // #9140 review: a row that stays stale through fleet.find's retries is its own reason, not "unavailable".
    [Fact]
    public async Task A_target_whose_roster_row_stays_stale_is_refused_as_stale_with_its_retry_hint()
    {
        Own();
        var result = await RosterCli(Roster("stale"));
        Assert.Equal(5, result.Exit);
        Assert.Equal(("refused", "target-stale"), (result.Json.GetProperty("outcome").GetString(),
            result.Json.GetProperty("reason").GetString()));
        Assert.Contains("fleet end: " + FleetEndCommands.Hint("target-stale"), result.Error);
        Assert.Equal(0, injector.Calls);
    }

    // #9140 review: a completed batch exits 0, so each refused row carries its own next step, naming the session.
    [Fact]
    public async Task A_completed_batch_prints_the_next_step_for_each_refused_session()
    {
        Own();
        var missing = Guid.NewGuid().ToString();
        var result = await RosterCli(Roster(), true, ids: [missing, id]);
        Assert.Equal(0, result.Exit);
        Assert.Contains($"fleet end: {missing}: " + FleetEndCommands.Hint("target-not-found"), result.Error);
        Assert.DoesNotContain($"fleet end: {id}:", result.Error);
    }

    // #9140 review: a hint's next step is a command that exists; lookup is `sessions find`.
    [Fact]
    public void No_refusal_hint_names_a_fleet_find_command()
    {
        Assert.All(FleetEndCommands.Reasons.Select(FleetEndCommands.Hint).OfType<string>(), hint => Assert.DoesNotContain("fleet find", hint));
        Assert.Contains("sessions find", FleetEndCommands.Hint("scope"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_same_id_cli_retry_returns_the_recorded_end_without_a_roster_read_or_second_stop(bool batch)
    {
        Own();
        var roster = Roster();
        var request = Guid.NewGuid();
        Assert.Equal(0, (await RosterCli(roster, batch, request)).Exit);
        roster.Unavailable = true;
        var replay = await RosterCli(roster, batch, request);
        Assert.Equal(0, replay.Exit);
        Assert.Equal((1, 1), (roster.Reads, injector.Calls));
    }

    [Fact]
    public async Task An_unresolved_batch_target_does_not_prevent_other_targets_or_change_replay_results()
    {
        Own();
        var roster = Roster();
        var missing = Guid.NewGuid().ToString();
        var request = Guid.NewGuid();
        var result = await RosterCli(roster, true, request, [missing, id]);
        Assert.Equal(0, result.Exit);
        Assert.Equal(["refused", "ended"], result.Json.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("outcome").GetString()));
        Assert.Equal((2, 1), (roster.Reads, injector.Calls));
        roster.Unavailable = true;
        var replay = await RosterCli(roster, true, request, [missing, id]);
        Assert.Equal(0, replay.Exit);
        Assert.Equal(result.Json.GetProperty("results").GetRawText(), replay.Json.GetProperty("results").GetRawText());
        Assert.Equal((2, 1), (roster.Reads, injector.Calls));
    }

    // #9649: a batch row that waits on the audit lock past the production 2 s, as on a loaded runner, still ends its target.
    [Fact]
    public async Task A_batch_row_that_waits_on_the_audit_lock_still_ends_its_target()
    {
        Own();
        var roster = Roster();
        Task<(int Exit, JsonElement Json, string Error)> run;
        using (HoldAuditLock())
        {
            run = Task.Run(() => RosterCli(roster, true));
            await Task.Delay(TimeSpan.FromMilliseconds(6000));
        }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Json.TryGetProperty("results", out var rows), result.Json.GetRawText());
        Assert.Equal(["ended"], rows.EnumerateArray().Select(r => r.GetProperty("outcome").GetString()));
    }

    // #9535: an audit lock that is never released fails a fixture end in bounded time instead of hanging the test.
    [Fact]
    public async Task A_never_released_audit_lock_fails_a_provenance_end_in_bounded_time()
    {
        lockSlowdown = 1;
        using var held = HoldAuditLock();
        var receipt = await Task.Run(() => EndByRecord(Provenance((_, process) => process is { Id: 700 }))).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("audit-unavailable", receipt.Reason);
    }

    [Fact]
    public async Task A_short_id_cannot_end_a_different_full_identity_that_only_the_grant_knows()
    {
        Own();
        var roster = Roster();
        var machine = roster.Machines[0];
        roster.Machines = [machine with { Sessions = [machine.Sessions[0] with { SessionId = id[..^1] + (id[^1] == 'a' ? "b" : "a") }] }];
        var result = await RosterCli(roster, session: id.Replace("-", "")[..16]);
        Assert.Equal(5, result.Exit);
        Assert.Equal(("scope", 0), (result.Json.GetProperty("reason").GetString(), injector.Calls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_or_unavailable_roster_refuses_instead_of_using_native_target_facts(bool missing)
    {
        Own();
        var roster = Roster();
        roster.Unavailable = true;
        var result = await Cli(Pipe(roster: roster, missingRoster: missing));
        Assert.Equal(6, result.Exit);
        Assert.Equal("unavailable", result.Json.GetProperty("reason").GetString());
        Assert.Equal(0, injector.Calls);
        Assert.DoesNotContain("private fixture text", result.Json.GetRawText());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-machine")]
    [InlineData("wrong-id")]
    [InlineData("stale")]
    [InlineData("unavailable")]
    public async Task Invalid_roster_answers_fail_closed_without_exposing_private_details(string problem)
    {
        var calls = 0;
        var result = await FleetEndCommands.ReadTargetAsync(id, Device, (op, data) =>
        {
            calls++;
            Assert.Equal(FleetList.FindOp, op);
            var query = JsonSerializer.SerializeToElement(data);
            Assert.True(query.GetProperty("fresh").GetBoolean());
            Assert.Equal(Device, query.GetProperty("machine").GetString());
            if (problem == "unavailable") { throw new IOException("private fixture text"); }
            return Task.FromResult(problem == "missing" ? JsonSerializer.SerializeToElement(new { })
                : JsonSerializer.SerializeToElement(new
                {
                    result = "found",
                    fleetScope = "123",
                    session = new
                    {
                        node = "agent_bridge_" + id.Replace("-", "")[..16],
                        sessionId = problem == "wrong-id" ? "" : id,
                        machine = problem == "wrong-machine" ? new string('b', 32) : Device,
                        state = "idle",
                        online = true,
                        trust = "own-account",
                        stale = problem == "stale"
                    }
                }));
        });
        Assert.Null(result.Session);
        Assert.Equal(problem == "stale" ? "target-stale" : "unavailable", result.Problem);
        Assert.Equal(1, calls);
    }

    // #9129: an offline target is its own local reason with a next step, not "scope".
    [Fact]
    public async Task An_offline_roster_lookup_names_its_own_reason()
    {
        var result = await FleetEndCommands.ReadTargetAsync(id, Device, (_, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { result = "offline", fleetScope = "123" })));
        Assert.Equal((null, "target-offline"), (result.Session, result.Problem));
        Assert.NotNull(FleetEndCommands.Hint("target-offline"));
    }
}
