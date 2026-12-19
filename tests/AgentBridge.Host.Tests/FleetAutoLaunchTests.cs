using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetAutoLaunchTests
{
    static readonly string Self = new('a', 32), Peer = new('b', 32);
    static FleetPlacementCandidate Candidate(string id, double queue = 0) => new(id,
        new(1, "", DateTimeOffset.UtcNow, 20, null, 4, null, 1, null, queue, null),
        new(id, DateTimeOffset.UtcNow, true, true, false, true, true));

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("grant-exhausted", false)]
    [InlineData("grant-revoked", false)]
    [InlineData("scope", false)]
    [InlineData("lost", false)]
    [InlineData("disk", false)]
    [InlineData(null, false, true)]
    [InlineData(null, true, true)]
    public async Task Placement_records_the_best_exact_target_and_never_retries_a_grant_refusal(string? refusal, bool chooseLocal, bool ungranted = false)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, ungranted ? AgentProtocol.ScopeReadReply : AgentProtocol.ScopeReadReplyLaunch, depth: ungranted ? 1 : 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link();
        var requests = LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!;
        var sends = 0;
        var input = new FleetLaunchInput(1, Guid.NewGuid(), ungranted ? Guid.Empty : Guid.NewGuid(), "worker", "repo", "claude", "auto",
            LaunchProfile: "default", Permissions: "ask");
        var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), requests,
            (query, _) => { Assert.Equal(input.LaunchProfile, query.LaunchProfile); Assert.Equal(input.Permissions, query.Permissions);
                Assert.Equal(ungranted, query.Ungranted);
                return Task.FromResult(Candidate(Self, chooseLocal ? 0 : 2)); }, (_, sent) =>
            {
                sends++;
                Assert.Equal(chooseLocal ? Self : Peer, sent.Target);
                if (refusal == "lost") { throw new IOException("lost reply"); }
                if (refusal == "disk") { Directory.CreateDirectory(Path.Combine(f.Root, LaunchRequestStore.FileName) + ".tmp"); }
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1,
                    new(refusal is null ? LaunchOutcome.Unconfirmed : LaunchOutcome.Refused), null, false, null, null, refusal));
            });
        var receipt = await adapter.RunAsync(caller, input);
        Assert.Equal(input.LaunchProfile, link.Query?.LaunchProfile);
        Assert.Equal(input.Permissions, link.Query?.Permissions);
        Assert.Equal(ungranted, link.Query?.Ungranted);
        Assert.Equal(chooseLocal ? Self : Peer, receipt.Target);
        Assert.Equal(refusal switch { "lost" => "audit-unavailable", "disk" => "audit-unavailable", _ => refusal }, receipt.Reason);
        if (refusal == "disk") { Assert.Equal(LaunchOutcome.Unconfirmed, receipt.Result.Outcome);
            Directory.Delete(Path.Combine(f.Root, LaunchRequestStore.FileName) + ".tmp"); }
        Assert.Contains("Recommendation", receipt.PlacementReason);
        Assert.Equal(1, sends);
        Assert.Equal("duplicate-id", (await adapter.RunAsync(caller, input)).Reason);
        Assert.Equal(1, sends);
        var rows = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "audit"), "agents-*.jsonl")));
        Assert.Contains(receipt.Target!, rows);
        Assert.Contains(receipt.PlacementReason!, rows);
        var reopened = LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!;
        Assert.Contains(reopened.All(), r => r.Id.StartsWith("auto-") && r.Finished);
        var restarted = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), reopened,
            (_, _) => throw new Exception("must not observe again"), (_, _) => throw new Exception("must not redispatch"));
        Assert.Equal("duplicate-id", (await restarted.RunAsync(caller, input)).Reason);
        for (var i = 0; i < 4; i++) { Assert.Equal("duplicate-id", (await adapter.RunAsync(caller, input)).Reason); }
        Assert.Equal(ungranted ? null : "policy", (await adapter.RunAsync(caller, input with { Request = Guid.NewGuid() })).Reason);
        Assert.Equal(ungranted ? 2 : 1, sends);
        Assert.Equal(ungranted ? 2 : 1, requests.All().Count);
        var interrupted = input with { Request = Guid.NewGuid() };
        var id = "auto-" + AgentPipeLaunch.Key(credentials.PrincipalOf(caller), interrupted.Request.ToString("D"))[5..];
        requests.Enqueue(id, JsonSerializer.Serialize(interrupted, ProtocolJson.Options));
        var recovered = LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!;
        FleetAutoLaunch.Restore(recovered);
        Assert.All(recovered.All(), r => Assert.True(r.Finished));
        var afterCrash = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), recovered,
            (_, _) => throw new Exception("must not re-place"), (_, _) => throw new Exception("must not redispatch"));
        Assert.Equal("duplicate-id", (await afterCrash.RunAsync(caller, interrupted)).Reason);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "pending trust", false)]
    [InlineData(true, "pending permissions", false)]
    public void Only_an_available_launcher_without_a_pending_question_is_eligible(bool available, string? busy, bool eligible)
    {
        var offered = new LaunchOptions { Defaults = new() { Permissions = "ask" }, Busy = busy,
            Agents = [new() { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }] };
        Assert.Equal(eligible, FleetAutoLaunch.Offers(new("repo", "claude", null, null, null), offered, available, new([], ["claude"], [])));
    }

    [Fact]
    public void With_restrictions_off_placement_admits_what_grantless_launch_admits()
    {
        var offered = new LaunchOptions { Defaults = new() { Permissions = "ask" },
            Workspaces = [new() { Label = "repo", Path = "unused", Isolate = true }, new() { Label = "secret", Path = "unused", Isolate = true }],
            Agents = [new() { Id = "claude", Label = "Claude", Kind = AgentKind.Claude }] };
        var off = new AgentPolicy { ExcludedWorkspaces = ["secret"] };
        Assert.Equal((true, true), FleetAutoLaunch.Admits(new("repo", "claude", null, null, null, Ungranted: true), offered, true, off));
        Assert.Equal((true, false), FleetAutoLaunch.Admits(new("secret", "claude", null, null, null, Ungranted: true), offered, true, off));
        Assert.Equal((false, true), FleetAutoLaunch.Admits(new("repo", "claude", null, null, null, null, "allowAll", Ungranted: true), offered, true, off));
        Assert.Equal((false, false), FleetAutoLaunch.Admits(new("repo", "claude", null, null, null), offered, true, off with { Restrictions = true }));
        var listed = off with { Restrictions = true, InboundLocal = new() { Launch = new(["repo"], ["claude"], [], true) } };
        Assert.Equal((true, true), FleetAutoLaunch.Admits(new("repo", "claude", null, null, null, null, "allowAll"), offered, true, listed));
        Assert.Equal((false, false), FleetAutoLaunch.Admits(new("repo", "claude", null, null, null), offered, true, off));
        // Phase 1 (owner, Dec 13 16:24): an ungranted launch may also use an approved plain workspace; a grant's may not.
        var plain = offered with { Workspaces = [.. offered.Workspaces, new() { Label = "plain", Path = "unused" }] };
        Assert.Equal((true, true), FleetAutoLaunch.Admits(new("plain", "claude", null, null, null, Ungranted: true), plain, true, off));
        Assert.Equal((true, false), FleetAutoLaunch.Admits(new("plain", "claude", null, null, null, null, "allowAll"), plain, true,
            listed with { InboundLocal = new() { Launch = new(["approved"], ["claude"], [], true) } }));
    }

    // Review of #8093: placement dropped the headless requirement, so `--target auto` could choose a host whose headless Codex
    // is off, which then refused. A console Codex launch never needed the offer, and Copilot's headless placement is as it was.
    [Theory]
    [InlineData("codex", true, true, true)]
    [InlineData("codex", true, null, false)]
    [InlineData("codex", null, null, true)]
    [InlineData("copilot", true, null, true)]
    public void A_host_is_a_candidate_for_a_headless_Codex_launch_only_while_it_offers_one(string agent, bool? headless, bool? offers, bool eligible)
    {
        var offered = new LaunchOptions { Defaults = new() { Permissions = "ask" },
            Agents = [new() { Id = agent, Label = agent, Kind = agent == "codex" ? AgentKind.Codex : AgentKind.Copilot, Headless = offers }] };
        Assert.Equal(eligible, FleetAutoLaunch.Offers(new("repo", agent, null, null, null, Headless: headless), offered, true, new([], [agent], [])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task Placement_asks_this_host_and_its_peers_with_the_launchs_headless_requirement(bool? headless)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReply, depth: 1);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link();
        FleetPlacementQuery? local = null;
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "worker", "repo", "codex", "auto", Permissions: "allowAll", Headless: headless);
        var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!,
            (query, _) => { local = query; return Task.FromResult(Candidate(Self)); },
            (_, _) => Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1, new(LaunchOutcome.Unconfirmed), null, false, null, null, null)));

        await adapter.RunAsync(caller, input);

        Assert.NotNull(local);
        Assert.Equal((headless, headless), (local.Headless, link.Query?.Headless));
    }

    [Theory]
    [InlineData("agency", "worker", "ask", true, true, true)]
    [InlineData("agency", "worker", "ask", false, true, false)]
    [InlineData("agency", "worker", "ask", true, false, false)]
    [InlineData("agency", null, null, true, false, false)]
    [InlineData("agency", null, null, true, true, true)]
    [InlineData("agency", "worker", "allowAll", true, true, false)]
    [InlineData("claude", "worker", "ask", true, true, false)]
    [InlineData("claude", "default", "ask", true, false, true)]
    [InlineData("claude", null, "allowAll", true, false, false)]
    [InlineData("claude", null, null, false, false, true)]
    public void Choices_must_fit_the_agent_and_inbound_policy_before_ranking(string agent, string? profile,
        string? permissions, bool offeredProfile, bool allowedProfile, bool eligible)
    {
        var offered = new LaunchOptions { Defaults = new() { Permissions = "allowAll" },
            Agents = [new() { Id = agent, Label = agent, Kind = AgentKind.Claude, Profiles = offeredProfile ? ["worker"] : [] }] };
        Assert.Equal(eligible, FleetAutoLaunch.Offers(new("repo", agent, null, null, null, profile, permissions),
            offered, true, new([], [agent], allowedProfile ? ["worker"] : [])));
        Assert.True(FleetAutoLaunch.Offers(new("repo", agent, null, null, null, null, "allowAll"),
            offered with { Agents = [offered.Agents[0] with { Profiles = ["worker"] }] }, true, new([], [agent], ["worker"], true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_or_lost_authenticated_roster_never_dispatches_even_locally(bool duringRecheck)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link { Connected = duringRecheck };
        var observations = 0;
        var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!, (_, _) =>
            {
                if (++observations == 2) { link.Connected = false; }
                return Task.FromResult(Candidate(Self));
            }, (_, _) => throw new Exception("must not dispatch without a current roster"));
        var receipt = await adapter.RunAsync(caller, new(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto"));
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal("target-offline", receipt.Reason);
    }

    // #7793: one host that could not be observed refused the whole placement, though another could take the launch.
    [Theory]
    [InlineData("offline", true, null)]
    [InlineData("untrusted", true, null)]
    [InlineData("binding", true, null)]
    [InlineData("local", true, null)]
    [InlineData("offline", false, "target-offline")]
    [InlineData("untrusted", false, "peer-not-trusted")]
    [InlineData("binding", false, "unavailable")]
    public async Task A_host_that_cannot_be_observed_is_passed_over_and_its_failure_answers_only_when_no_other_host_can_be_chosen(
        string failure, bool anotherCanTakeIt, string? reason)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        var sent = new List<string?>();
        var log = new List<string>();
        var local = 0;
        var adapter = new FleetAutoLaunch(new Link { Failure = failure == "local" ? null : failure }, credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!, (_, _) =>
            {
                if (failure == "local" && ++local == 1) { throw new InvalidOperationException("fleet placement discovery busy"); }
                return Task.FromResult(anotherCanTakeIt ? Candidate(Self) : Candidate(Self) with { Load = null });
            }, (_, launch) =>
            {
                sent.Add(launch.Target);
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1, new(LaunchOutcome.Unconfirmed), null, false, null, null, null));
            }, log: log.Add);

        var receipt = await adapter.RunAsync(caller, input);

        Assert.Equal(reason, receipt.Reason);
        Assert.Equal(anotherCanTakeIt ? [failure == "local" ? Peer : Self] : [], sent);
        Assert.Equal(anotherCanTakeIt ? LaunchOutcome.Unconfirmed : LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Contains(log, line => line.Contains("could not be observed"));
    }

    // #7834: every presence message is a new snapshot, so a phone coming or going mid-placement refused the launch.
    [Theory]
    [InlineData("phone-arrived", true)]
    [InlineData("same-again", true)]
    [InlineData("host-left", false)]
    [InlineData("host-arrived", false)]
    public async Task A_presence_message_during_placement_refuses_only_when_the_hosts_present_have_changed(string change, bool launches)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link();
        PresenceEntry host = new(Peer, "fixture", "host", now), phone = new(new('c', 32), "fixture", "client", now);
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        var sends = 0;
        var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!, (_, _) =>
            {
                link.Replaced = new(change switch
                {
                    "phone-arrived" => [host, phone],
                    "same-again" => [host],
                    "host-left" => [phone],
                    _ => [host, phone with { Kind = "host" }],
                }, null);
                return Task.FromResult(Candidate(Self));
            }, (_, _) =>
            {
                sends++;
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1, new(LaunchOutcome.Unconfirmed), null, false, null, null, null));
            });

        var receipt = await adapter.RunAsync(caller, input);

        Assert.Equal(launches ? 1 : 0, sends);
        Assert.Equal(launches ? null : "target-offline", receipt.Reason);
        Assert.Equal(launches ? LaunchOutcome.Unconfirmed : LaunchOutcome.Refused, receipt.Result.Outcome);
    }

    [Theory]
    [InlineData("known", "peer")]
    [InlineData("incomplete", null)]
    [InlineData("missing-load", "self")]
    [InlineData("unknown-queue", "self")]
    public async Task An_incomplete_machine_aggregate_or_unknown_load_never_wins_placement(
        string evidence, string? selected)
    {
        using var f = new Fixture();
        var now = f.Time.GetUtcNow();
        var credentials = new AgentCredentials(f.Root, Self, f.Time);
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now,
            AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link { Placement = (_, candidate) => PlacementEvidence(candidate, evidence, now) };
        var requests = LaunchRequestStore.Open(f.Root, f.Time).Store!;
        var targets = new List<string>();
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        await using var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), requests,
            (_, _) => Task.FromResult(PlacementEvidence(Candidate(Self, 2), "known", now)),
            (_, sent) =>
            {
                targets.Add(Assert.IsType<string>(sent.Target));
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1,
                    new(LaunchOutcome.Unconfirmed), null, false, null, null, "unconfirmed"));
            }, clock: f.Time);

        var receipt = await adapter.RunAsync(caller, input);
        var expected = selected switch { "peer" => Peer, "self" => Self, _ => null };
        Assert.Equal(expected, receipt.Target);
        if (expected is null)
        {
            Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
            Assert.Equal("target-offline", receipt.Reason);
            Assert.Contains("eligibility binding", receipt.PlacementReason);
            Assert.Empty(targets);
        }
        else
        {
            Assert.Equal(LaunchOutcome.Unconfirmed, receipt.Result.Outcome);
            Assert.Equal(expected, Assert.Single(targets));
            Assert.Contains("Recommendation", receipt.PlacementReason);
        }
        Assert.True(Assert.Single(requests.All()).Finished);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("missing-load")]
    [InlineData("unknown-queue")]
    public async Task A_selected_machine_losing_complete_or_known_load_evidence_never_dispatches_or_replaces_it(
        string evidence)
    {
        using var f = new Fixture();
        var now = f.Time.GetUtcNow();
        var credentials = new AgentCredentials(f.Root, Self, f.Time);
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now,
            AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var peerReads = 0;
        var link = new Link
        {
            Placement = (read, candidate) =>
            {
                peerReads = read;
                return PlacementEvidence(candidate, read == 1 ? "known" : evidence, now);
            }
        };
        var requests = LaunchRequestStore.Open(f.Root, f.Time).Store!;
        var targets = new List<string>();
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto");
        await using var adapter = new FleetAutoLaunch(link, credentials, new Mode(), new(f.Root), requests,
            (_, _) => Task.FromResult(PlacementEvidence(Candidate(Self, 2), "known", now)),
            (_, sent) =>
            {
                targets.Add(Assert.IsType<string>(sent.Target));
                return Task.FromResult(new FleetLaunchReceipt(input.Request, input.Grant, 1,
                    new(LaunchOutcome.Unconfirmed), null, false, null, null, "unconfirmed"));
            },
            clock: f.Time);

        var receipt = await adapter.RunAsync(caller, input);
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal("policy", receipt.Reason);
        Assert.Equal(Peer, receipt.Target);
        Assert.Equal(2, peerReads);
        Assert.Contains("Recommendation", receipt.PlacementReason);
        Assert.Empty(targets);
        Assert.True(Assert.Single(requests.All()).Finished);
    }

    static FleetPlacementCandidate PlacementEvidence(FleetPlacementCandidate candidate, string evidence, DateTimeOffset now)
    {
        candidate = candidate with
        {
            Load = candidate.Load! with { ObservedAt = now },
            Eligibility = candidate.Eligibility! with { ObservedAt = now }
        };
        return evidence switch
        {
            "known" => candidate,
            "incomplete" => candidate with { Eligibility = candidate.Eligibility with { Complete = false } },
            "missing-load" => candidate with { Load = null },
            "unknown-queue" => candidate with { Load = candidate.Load with { RunQueueAvg = null } },
            _ => throw new ArgumentException("unknown placement evidence", nameof(evidence))
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_present_authenticated_host_can_probe_placement(bool host)
    {
        using var f = new Fixture();
        using var key = P256KeyPair.Generate();
        var adapter = new FleetAutoLaunch(new Link(), new(f.Root, Self), new Mode(), new(f.Root), null,
            (_, _) => Task.FromResult(Candidate(Self)), (_, _) => throw new Exception("must not launch"));
        var channel = new LiteChannel(Wire.DeviceId(key.Public), host ? "host" : "person", key.Public, Self, "fixture", true);
        var query = JsonSerializer.SerializeToElement(new FleetPlacementQuery("repo", "claude", null, null, null), ProtocolJson.Options);
        if (host) { Assert.Equal(Self, (await adapter.ProbeAsync(channel, query)).DeviceId); }
        else { await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ProbeAsync(channel, query)); }
    }

    [Theory]
    [InlineData("full")]
    [InlineData("stale")]
    [InlineData("held")]
    [InlineData("binding")]
    [InlineData("recheck")]
    [InlineData("kill")]
    [InlineData("audit")]
    [InlineData("ledger")]
    [InlineData("offline")]
    [InlineData("untrusted")]
    public async Task Unknown_unhealthy_changed_or_unauditable_placement_is_a_closed_refusal(string failure)
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var link = new Link { Failure = failure };
        var mode = new Mode { On = failure != "kill" };
        if (failure == "audit") { File.WriteAllText(Path.Combine(f.Root, "audit"), "blocked"); }
        var adapter = new FleetAutoLaunch(link, credentials, mode, new(f.Root),
            LaunchRequestStore.Open(f.Root, TimeProvider.System).Store,
            (_, _) =>
            {
                if (failure == "ledger") { Directory.CreateDirectory(Path.Combine(f.Root, LaunchRequestStore.FileName) + ".tmp"); }
                return Task.FromResult(Candidate(Self) with { Load = null });
            },
            (_, _) => throw new Exception("must not dispatch"));
        var result = await adapter.RunAsync(caller, new(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto"));
        Assert.Equal(LaunchOutcome.Refused, result.Result.Outcome);
        Assert.NotNull(result.Reason);
        if (failure is "recheck" or "ledger")
        {
            using var row = JsonDocument.Parse(File.ReadLines(Assert.Single(Directory.GetFiles(Path.Combine(f.Root, "audit"), "launches-*.jsonl"))).Last());
            Assert.Equal(failure == "ledger" ? "audit-unavailable" : "policy", row.RootElement.GetProperty("reason").GetString());
            Assert.Contains("Recommendation", result.PlacementReason);
        }
        if (failure == "ledger") { Directory.Delete(Path.Combine(f.Root, LaunchRequestStore.FileName) + ".tmp"); }
        var recovered = LaunchRequestStore.Open(f.Root, TimeProvider.System).Store!;
        FleetAutoLaunch.Restore(recovered);
        Assert.All(recovered.All(), r => Assert.True(r.Finished));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incoming_probes_cancel_local_discovery_on_caller_cancellation_or_deadline(bool callerCancels)
    {
        using var f = new Fixture();
        using var key = P256KeyPair.Generate();
        using var cancellation = new CancellationTokenSource();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var adapter = new FleetAutoLaunch(new Link(), new(f.Root, Self), new Mode(), new(f.Root), null,
            (_, ct) =>
            {
                if (callerCancels) { cancellation.Cancel(); } else { time.Advance(TimeSpan.FromSeconds(31)); }
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(Candidate(Self));
            }, (_, _) => throw new Exception("must not launch"), clock: time);
        var channel = new LiteChannel(Wire.DeviceId(key.Public), "host", key.Public, Self, "fixture", true);
        var query = JsonSerializer.SerializeToElement(new FleetPlacementQuery("repo", "claude", null, null, null), ProtocolJson.Options);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ProbeAsync(channel, query, cancellation.Token));
    }

    [Fact]
    public async Task Automatic_placement_cancels_local_observation_before_dispatch_at_its_deadline()
    {
        using var f = new Fixture();
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var time = new FakeTimeProvider(now);
        var adapter = new FleetAutoLaunch(new Link(), credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, time).Store!, (_, ct) =>
            {
                time.Advance(TimeSpan.FromSeconds(31));
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(Candidate(Self));
            }, (_, _) => throw new Exception("must not dispatch"), clock: time);
        var receipt = await adapter.RunAsync(caller, new(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto"));
        Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
        Assert.Equal("unavailable", receipt.Reason);
    }

    // Bounds only a failure: fake time drives the deadline, while entry and completion need pool threads under CI load.
    static readonly TimeSpan BlockedProbeBound = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_synchronously_blocked_local_probe_times_out_during_selection_or_recheck(bool recheck)
    {
        using var f = new Fixture();
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var credentials = new AgentCredentials(f.Root, Self);
        var now = DateTimeOffset.UtcNow;
        var token = credentials.Mint(Guid.NewGuid().ToString("D"), "person-launch", 100, now, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        var caller = credentials.Check(token, new([new PeerProcess(100, now, "agent.exe")], true)).Accepted!;
        var time = new FakeTimeProvider(now);
        var observations = 0;
        var adapter = new FleetAutoLaunch(new Link(), credentials, new Mode(), new(f.Root),
            LaunchRequestStore.Open(f.Root, time).Store!, (_, _) =>
            {
                if (Interlocked.Increment(ref observations) == (recheck ? 2 : 1))
                {
                    entered.SetResult();
                    try { gate.Wait(); }
                    finally { exited.SetResult(); }
                }
                var candidate = Candidate(Self);
                return Task.FromResult(candidate with { Load = candidate.Load! with { ObservedAt = time.GetUtcNow() },
                    Eligibility = candidate.Eligibility! with { ObservedAt = time.GetUtcNow() } });
            }, (_, _) => throw new Exception("must not dispatch"), clock: time);
        var pending = Task.Run(() => adapter.RunAsync(caller,
            new(1, Guid.NewGuid(), Guid.NewGuid(), "worker", "repo", "claude", "auto")));
        try
        {
            // #5393: the 30 s deadline is armed before the worker enters, so only real-time bounds remain. Under thread-pool
            // starvation a 5 s entry bound failed before Advance; the finally then released the gate and its dispatch masked that.
            await entered.Task.WaitAsync(BlockedProbeBound);
            time.Advance(TimeSpan.FromSeconds(31));
            var receipt = await pending.WaitAsync(BlockedProbeBound);
            Assert.Equal(LaunchOutcome.Refused, receipt.Result.Outcome);
            Assert.Equal("unavailable", receipt.Reason);
            Assert.Equal(recheck ? Self : null, receipt.Target);
            Assert.Equal(recheck ? 2 : 1, observations);
        }
        finally
        {
            gate.Set();
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task An_incoming_probe_deadline_cancels_a_synchronously_blocked_local_probe()
    {
        using var f = new Fixture();
        using var key = P256KeyPair.Generate();
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var adapter = new FleetAutoLaunch(new Link(), new(f.Root, Self), new Mode(), new(f.Root), null, (_, _) =>
        {
            entered.SetResult();
            try { gate.Wait(); }
            finally { exited.SetResult(); }
            return Task.FromResult(Candidate(Self));
        }, (_, _) => throw new Exception("must not launch"), clock: time);
        var channel = new LiteChannel(Wire.DeviceId(key.Public), "host", key.Public, Self, "fixture", true);
        var query = JsonSerializer.SerializeToElement(new FleetPlacementQuery("repo", "claude", null, null, null), ProtocolJson.Options);
        var pending = Task.Run(() => adapter.ProbeAsync(channel, query));
        try
        {
            // #7501: as in #5393, a starved pool missed the 5 s entry bound and the finally's clean completion masked it.
            await entered.Task.WaitAsync(BlockedProbeBound);
            time.Advance(TimeSpan.FromSeconds(31));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(BlockedProbeBound));
        }
        finally
        {
            gate.Set();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Blocked_discovery_keeps_its_slot_after_timeout_and_shutdown_drains_the_worker(bool timeout, bool stop)
    {
        using var f = new Fixture();
        using var key = P256KeyPair.Generate();
        using var release = new ManualResetEventSlim();
        using var stopping = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var calls = 0;
        CancellationToken workerToken = default;
        var adapter = new FleetAutoLaunch(new Link(), new(f.Root, Self), new Mode(), new(f.Root), null, (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            workerToken = ct;
            entered.TrySetResult();
            try { release.Wait(); }
            finally { exited.TrySetResult(); }
            return Task.FromResult(Candidate(Self));
        }, (_, _) => throw new Exception("must not launch"), clock: time, stopping: stopping.Token);
        var channel = new LiteChannel(Wire.DeviceId(key.Public), "host", key.Public, Self, "fixture", true);
        var query = JsonSerializer.SerializeToElement(new FleetPlacementQuery("repo", "claude", null, null, null), ProtocolJson.Options);
        var probes = new List<Task<FleetPlacementCandidate>> { adapter.ProbeAsync(channel, query) };
        Task? disposing = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (timeout)
            {
                time.Advance(TimeSpan.FromSeconds(31));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probes[0].WaitAsync(TimeSpan.FromSeconds(2)));
            }
            for (var i = 0; timeout && i < 3; i++)
            {
                var next = adapter.ProbeAsync(channel, query);
                probes.Add(next);
                await Assert.ThrowsAsync<InvalidOperationException>(() => next.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            Assert.Equal(1, Volatile.Read(ref calls));
            if (stop)
            {
                stopping.Cancel();
                Assert.True(workerToken.IsCancellationRequested);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ProbeAsync(channel, query));
            }
            disposing = Assert.IsAssignableFrom<IAsyncDisposable>(adapter).DisposeAsync().AsTask();
            Assert.Same(disposing, adapter.DisposeAsync().AsTask());
            // CancelAsync propagates to linked tokens asynchronously; first observe the probe's cancellation.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probes[0].WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(workerToken.IsCancellationRequested);
            Assert.False(disposing.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.ProbeAsync(channel, query));
            release.Set();
            await disposing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(exited.Task.IsCompletedSuccessfully);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            release.Set();
            try { await Task.WhenAll(probes).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { }
            if (disposing is not null) { await disposing.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
    }

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) { }
    }
    sealed class Link : IFleetLaunchLink
    {
        public string Self => FleetAutoLaunchTests.Self;
        public string Account => "fixture-account";
        public bool Connected { get; set; } = true;
        readonly PresenceSnapshot snapshot = new([new(Peer, "fixture", "host", DateTimeOffset.UtcNow)], null);
        public PresenceSnapshot? Replaced { get; set; }
        public PresenceSnapshot? AuthenticatedPresence => Connected ? Replaced ?? snapshot : null;
        public IReadOnlyList<PresenceEntry> Presence => [new(Peer, "fixture", "host", DateTimeOffset.UtcNow)];
        public string? Failure { get; init; }
        public Func<int, FleetPlacementCandidate, FleetPlacementCandidate>? Placement { get; init; }
        public FleetPlacementQuery? Query { get; private set; }
        int reads;
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement query, CancellationToken ct)
        {
            Assert.Equal(FleetAutoLaunch.Op, op);
            Assert.False(query.TryGetProperty("prompt", out _));
            Query = query.Deserialize<FleetPlacementQuery>(ProtocolJson.Options);
            if (Failure == "offline") { throw new LitePeerOfflineException("fixture"); }
            if (Failure == "untrusted") { throw new LitePeerNotTrustedException("fixture"); }
            var candidate = Candidate(Peer);
            reads++;
            if (Failure == "full" || Failure == "recheck" && reads > 1) { candidate = candidate with { Load = candidate.Load! with { RunQueueAvg = 5 } }; }
            if (Failure == "stale") { candidate = candidate with { Load = candidate.Load! with { ObservedAt = DateTimeOffset.UtcNow.AddMinutes(-1) } }; }
            if (Failure == "held") { candidate = candidate with { Eligibility = candidate.Eligibility! with { Held = true } }; }
            if (Failure == "binding") { candidate = candidate with { DeviceId = Self }; }
            candidate = candidate with { Load = candidate.Load! with { ObservedAt = candidate.Load.ObservedAt.AddSeconds(3) },
                Eligibility = candidate.Eligibility! with { ObservedAt = candidate.Eligibility.ObservedAt.AddSeconds(3) } };
            if (Placement is not null) { candidate = Placement(reads, candidate); }
            return Task.FromResult(JsonSerializer.SerializeToElement(candidate, ProtocolJson.Options));
        }
    }
}
