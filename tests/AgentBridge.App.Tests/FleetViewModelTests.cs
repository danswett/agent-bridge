using System.Text.Json;
using AgentBridge.App.Core.FleetView;
using AgentBridge.Protocol;
using Xunit;

// Fleet F1 (#7650): the Windows Fleet page's view model, from the roster only (ui.md §6.6, §6.6.1).
public sealed class FleetViewModelTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);
    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", C = "cccccccccccccccccccccccccccccccc";

    static RosterSession S(string machine, string node, string state = "idle", string? name = null, string? model = null, string? effort = null,
        string? context = null, bool stale = false) => new(machine, node, state, name, model, effort, context, stale);

    [Fact]
    public void A_fleet_list_reply_is_read_into_the_roster_and_unknown_stays_unknown()
    {
        using var doc = JsonDocument.Parse($$"""
        {
          "machines": [
            { "machine": "{{A}}", "state": "online", "machineName": "Studio", "complete": true, "lastSeen": "2026-12-15T20:59:00Z",
              "health": { "hostVersion": { "value": "0.1.14156", "observedAt": "2026-12-15T20:59:50Z" } },
              "sessionsByState": { "working": 1, "idle": 0 } },
            { "machine": "{{B}}", "state": "offline", "complete": false, "sessionsByState": { "working": -1 } },
            { "state": "online" }
          ],
          "sessions": [
            { "machine": "{{A}}", "node": "agent_bridge_0000000000000001", "state": "working", "name": "Fix it", "model": "gpt-6.1-sol",
              "effort": "high", "contextTier": "long_context", "machineOnline": true },
            { "machine": "{{B}}", "node": "agent_bridge_0000000000000002", "state": "idle", "machineOnline": false, "stale": true },
            { "machine": "{{A}}" }
          ]
        }
        """);
        var roster = FleetRoster.Read(doc.RootElement)!;
        Assert.Equal([new RosterMachine(A, true, "Studio", new DateTimeOffset(2026, 12, 15, 20, 59, 0, TimeSpan.Zero), true, "0.1.14156"),
            new RosterMachine(B, false)], roster.Machines.Select(m => m with { SessionsByState = null }));
        Assert.Equal(1, roster.Machines[0].SessionsByState!["working"]);
        Assert.Null(roster.Machines[1].SessionsByState); // a negative count is not a count
        Assert.Equal([S(A, "agent_bridge_0000000000000001", "working", "Fix it", "gpt-6.1-sol", "high", "long_context"),
            S(B, "agent_bridge_0000000000000002", stale: true)], roster.Sessions);
        Assert.Null(FleetRoster.Read(JsonDocument.Parse("[]").RootElement));
    }

    // #8288 row 16: a Running row keeps the roster's session id for opening that session, only when it binds to the row's node.
    [Fact]
    public void A_running_row_keeps_the_session_id_only_when_it_binds_to_its_node()
    {
        const string Id = "0123abcd-4567-89ef-0123-456789abcdef", Other = "fedcba98-7654-3210-fedc-ba9876543210";
        using var doc = JsonDocument.Parse($$"""
        {
          "machines": [ { "machine": "{{A}}", "state": "online", "complete": true } ],
          "sessions": [
            { "machine": "{{A}}", "node": "agent_bridge_0123abcd456789ef", "state": "idle", "name": "a", "sessionId": "{{Id}}" },
            { "machine": "{{A}}", "node": "agent_bridge_0000000000000002", "state": "idle", "name": "b", "sessionId": "{{Other}}" },
            { "machine": "{{A}}", "node": "agent_bridge_0123abcd456789ef", "state": "idle", "name": "c", "sessionId": "{{Id.ToUpperInvariant()}}" },
            { "machine": "{{A}}", "node": "agent_bridge_0000000000000004", "state": "idle", "name": "d" }
          ]
        }
        """);
        var rows = FleetViewModel.Build(FleetRoster.Read(doc.RootElement)!, Now).Cards[0].Running!.Rows;
        Assert.Equal([Id, null, null, null], rows.Select(r => r.SessionId));
    }

    // A paged read is used only whole: every page of one snapshot, in order, with every row (agent-operations.md "Paging").
    [Fact]
    public void A_paged_read_is_the_roster_only_with_every_page_of_one_snapshot()
    {
        JsonElement Page(int index, string snapshot = "s1", int rows = 2) => JsonDocument.Parse($$"""
            { "machines": [ { "machine": "{{A}}", "state": "online", "complete": true } ],
              "sessions": [ { "machine": "{{A}}", "node": "n{{index}}", "state": "idle" } ],
              "page": { "snapshot": "{{snapshot}}", "index": {{index}}, "count": 2, "rows": {{rows}}, "next": null } }
            """).RootElement;
        var whole = FleetRoster.Read(Page(0), Page(1))!;
        Assert.Equal(["n0", "n1"], whole.Sessions.Select(s => s.Node));
        Assert.Equal("2 sessions", FleetViewModel.Build(whole, Now).Cards[0].Line2);
        Assert.Null(FleetRoster.Read(Page(0)));                            // a page missing: never a confirmed shorter count
        Assert.Null(FleetRoster.Read(Page(1), Page(0)));                   // out of order
        Assert.Null(FleetRoster.Read(Page(0), Page(1, snapshot: "s2")));   // two snapshots
        Assert.Null(FleetRoster.Read(Page(0, rows: 3), Page(1, rows: 3))); // rows not all there
    }

    [Fact]
    public void Machines_are_online_first_then_offline_under_a_summary_line()
    {
        var page = FleetViewModel.Build(new([new(C, false, "Attic"), new(B, true, "Zed", Complete: true), new(A, true, "Alpha", Complete: true)], []), Now, viewing: B);
        Assert.Equal("3 machines · 2 online", page.Summary);
        Assert.Equal([("Alpha", "Online"), ("Zed", "Viewing"), ("Attic", "Offline")], page.Cards.Select(c => (c.Name, c.State)));
        Assert.Equal("", FleetViewModel.Build(FleetRoster.Empty, Now).Summary);
        Assert.Equal("1 machine · 1 online", FleetViewModel.Build(new([new(A, true)], []), Now).Summary);
    }

    // #7657, ui.md §6.6.1 rule 9: "· N tight" counts online, confirmed machines whose roster band is tight; at 0 it is left out.
    [Fact]
    public void The_page_line_counts_tight_machines_that_are_online_and_confirmed()
    {
        using var doc = JsonDocument.Parse($$"""
            { "machines": [
                { "machine": "{{A}}", "state": "online", "complete": true, "health": { "load": { "value": "tight", "state": "fresh", "observedAt": "2026-12-15T20:59:50Z" } } },
                { "machine": "{{B}}", "state": "online", "complete": true, "health": { "load": { "value": "tight", "state": "stale", "observedAt": "2026-12-15T20:59:50Z" } } },
                { "machine": "{{C}}", "state": "online", "complete": true, "health": { "load": { "value": "busy", "state": "fresh", "observedAt": "2026-12-15T20:59:50Z" } } }
              ], "sessions": [] }
            """);
        Assert.Equal(["tight", null, null], FleetRoster.Read(doc.RootElement)!.Machines.Select(m => m.LoadBand)); // a stale tight or an unknown word is unknown
        Assert.Equal("3 machines · 3 online · 1 tight", FleetViewModel.Build(FleetRoster.Read(doc.RootElement)!, Now).Summary);

        RosterMachine M(string id, string name, bool online = true, bool complete = true, string? band = "tight") => new(id, online, name, Complete: complete, LoadBand: band);
        Assert.Equal("3 machines · 3 online · 2 tight", FleetViewModel.Build(new([M(A, "machine-a"), M(B, "machine-b"), M(C, "machine-c", band: "healthy")], []), Now).Summary);
        // Offline, not confirmed, or no band reported: not counted, and with none counted the part is left out.
        Assert.Equal("3 machines · 2 online", FleetViewModel.Build(new([M(A, "machine-a", online: false), M(B, "machine-b", complete: false), M(C, "machine-c", band: null)], []), Now).Summary);
        Assert.Equal("1 machine · 1 online · 1 tight", FleetViewModel.Build(new([M(A, "machine-a")], [S(A, "n1")]), Now).Summary);
        Assert.Equal("1 machine · 1 online", FleetViewModel.Build(new([M(A, "machine-a")], [S(A, "n1", stale: true)]), Now).Summary);
    }

    [Fact]
    public void A_complete_machine_says_its_count_and_version_and_an_incomplete_one_is_not_confirmed()
    {
        var page = FleetViewModel.Build(new([new(A, true, "Studio", Complete: true, HostVersion: "0.1.14156"), new(B, true, "Lab", HostVersion: "0.1.14156"),
            new(C, true, "Den", Complete: true)], [S(A, "n1"), S(A, "n2"), S(B, "n3")]), Now);
        var (den, lab, studio) = (page.Cards[0], page.Cards[1], page.Cards[2]);
        Assert.Equal(("2 sessions · 0.1.14156", "0.1.14156"), (studio.Line2, studio.HostVersion));
        // Unconfirmed: neither the count nor the version, though the roster sent one.
        Assert.Equal((FleetViewModel.NotConfirmed, FleetViewModel.NotConfirmed, (string?)null), (lab.Line2, lab.Running!.Line, lab.HostVersion));
        Assert.Empty(lab.Running.Rows); // a row from an incomplete snapshot is not shown as a current session
        Assert.Equal(("0 sessions", FleetViewModel.NoSessions, (string?)null), (den.Line2, den.Running!.Line, den.HostVersion));
        // A stale row on a complete machine is a session not known to have ended: never a confirmed zero.
        var held = FleetViewModel.Build(new([new(A, true, Complete: true, HostVersion: "0.1.14156")], [S(A, "n1", stale: true)]), Now).Cards[0];
        Assert.Equal((FleetViewModel.NotConfirmed, FleetViewModel.NotConfirmed, (string?)null), (held.Line2, held.Running!.Line, held.HostVersion));
    }

    [Fact]
    public void Running_counts_by_state_with_zeros_left_out_or_the_plain_count_when_the_roster_has_none()
    {
        var counts = new Dictionary<string, int> { ["working"] = 3, ["idle"] = 1, ["waiting"] = 1, ["ending"] = 0, ["errored"] = 0 };
        var sessions = Enumerable.Range(1, 5).Select(i => S(A, $"n{i}")).ToList();
        Assert.Equal("3 working · 1 idle · 1 needs you",
            FleetViewModel.Build(new([new(A, true, Complete: true, SessionsByState: counts)], sessions), Now).Cards[0].Running!.Line);
        Assert.Equal("5 sessions", FleetViewModel.Build(new([new(A, true, Complete: true)], sessions), Now).Cards[0].Running!.Line);
    }

    [Fact]
    public void Session_rows_show_only_what_the_roster_has_and_the_first_five_then_show_all()
    {
        List<RosterSession> sessions =
        [
            S(A, "n1", "idle", "Docs", "claude-sonnet-5.5"),
            S(A, "n2", "waiting", "Review", "gpt-6.1-sol", "high", "long_context"),
            S(A, "n3", "working", null),
            S(A, "n4", "idle", "E"), S(A, "n5", "idle", "F"), S(A, "n6", "idle", "G"), S(A, "n7", "idle", "H"),
            S(B, "n8", "working", "Elsewhere"),
        ];
        var running = FleetViewModel.Build(new([new(A, true, Complete: true)], sessions), Now).Cards[0].Running!;
        Assert.Equal(7, running.Rows.Count);
        Assert.Equal([("Review", "Needs you", "gpt-6.1-sol · high · long_context"), ("Untitled session", "Working", null), ("Docs", "Idle", "claude-sonnet-5.5")],
            running.Rows.Take(3).Select(r => (r.Title, r.State, r.Line2)));
        Assert.Equal(5, running.First.Count);
        Assert.Equal("Show all 7", running.ShowAll);
        var few = FleetViewModel.Build(new([new(A, true, Complete: true)], sessions.Take(2).ToList()), Now).Cards[0].Running!;
        Assert.Equal((2, (string?)null), (few.First.Count, few.ShowAll));
    }

    [Fact]
    public void An_offline_machine_says_when_it_was_last_seen_and_shows_no_figures()
    {
        var page = FleetViewModel.Build(new([new(A, false, "Laptop", Now.AddMinutes(-2), HostVersion: "0.1.1", SessionsByState: new Dictionary<string, int> { ["idle"] = 4 }),
            new(B, false, "VM")], [S(A, "n1", stale: true)]), Now);
        var laptop = page.Cards.Single(c => c.Name == "Laptop");
        Assert.Equal(("Offline", "Last seen 2m ago", "Offline · last seen 2m ago"), (laptop.State, laptop.Line2, laptop.OfflineLine));
        Assert.Equal(((string?)null, (FleetRunning?)null, false), (laptop.HostVersion, laptop.Running, laptop.Online));
        var vm = page.Cards.Single(c => c.Name == "VM");
        Assert.Equal(((string?)null, "Offline"), (vm.Line2, vm.OfflineLine));
        Assert.Equal("2 machines · 0 online", page.Summary);
    }

    // F4 (#7653, ui.md §6.6): the update line is the roster's word, the version only when confirmed; only "pending" offers Update now.
    // Offline, Launch here's absence is said in words, and no update line is shown (rule 12).
    [Fact]
    public void The_update_line_and_Update_now_come_from_the_roster_update_state()
    {
        using var doc = JsonDocument.Parse($$"""
            { "machines": [ { "machine": "{{A}}", "state": "online", "health": {
                "updateState": { "value": "failed", "observedAt": "2026-12-15T20:59:50Z" } } } ], "sessions": [] }
            """);
        Assert.Equal("failed", FleetRoster.Read(doc.RootElement)!.Machines[0].UpdateState);

        FleetCard Card(string? update, bool complete = true, bool online = true) =>
            FleetViewModel.Build(new([new(A, online, "Studio", Now, complete, "0.1.14156", UpdateState: update)], []), Now).Cards[0];
        Assert.Equal(("Up to date · 0.1.14156", false), (Card("current").Updates, Card("current").UpdatePending));
        Assert.Equal(("Update available · running 0.1.14156", true), (Card("pending").Updates, Card("pending").UpdatePending));
        Assert.Equal("Update available", Card("pending", complete: false).Updates);
        Assert.Equal(("The last update failed", false), (Card("failed").Updates, Card("failed").UpdatePending));
        Assert.Equal(FleetViewModel.UpdatesNotReported, Card(null).Updates);
        Assert.Null(Card("current").LaunchWhy);
        var offline = Card("pending", online: false);
        Assert.Equal(((string?)null, false, "Offline: it can't start sessions now."), (offline.Updates, offline.UpdatePending, offline.LaunchWhy));
    }

    [Fact]
    public void Update_all_machines_words_its_summary_and_follows_each_press_to_the_machines_own_result()
    {
        Assert.Null(UpdateAll.Summary([]));
        Assert.Equal("Update all machines: 2 updated, 1 not sent, 1 waiting to go.",
            UpdateAll.Summary([UpdateAll.Waiting, UpdateAll.Updated, UpdateAll.NotSent, UpdateAll.Updated]));

        UpdateResult Last(string request, UpdateOutcome outcome) => new() { Outcome = outcome, Request = request, At = Now };
        UpdateAllTurn Turn(string phase = UpdateAll.UnderWay) => new("desk") { Phase = phase, Request = "r1" };
        var turn = Turn();
        UpdateAll.Follow(turn, new UpdateState { Last = Last("r0", UpdateOutcome.Updated) });
        Assert.Equal(UpdateAll.UnderWay, turn.Phase);
        UpdateAll.Follow(turn, new UpdateState { Last = Last("r1", UpdateOutcome.Updated) });
        Assert.Equal(UpdateAll.Updated, turn.Phase);
        turn = Turn(UpdateAll.NoAnswer);
        UpdateAll.Follow(turn, new UpdateState { Last = Last("r1", UpdateOutcome.Failed) });
        Assert.Equal(UpdateAll.NotUpdated, turn.Phase);

        // A newer Update now replaces it only once this machine was seen carrying ours out; a refusal already ended is kept.
        turn = Turn();
        UpdateAll.Follow(turn, new UpdateState { RequestNow = true, Request = "r2" });
        Assert.Equal(UpdateAll.UnderWay, turn.Phase);
        UpdateAll.Follow(turn, new UpdateState { RequestNow = true, Request = "r1" });
        UpdateAll.Follow(turn, new UpdateState { RequestNow = true, Request = "r2" });
        Assert.Equal(UpdateAll.NotUpdated, turn.Phase);
        turn = Turn(UpdateAll.NotSent);
        UpdateAll.Follow(turn, new UpdateState { Last = Last("r1", UpdateOutcome.Updated) });
        Assert.Equal(UpdateAll.NotSent, turn.Phase);
    }
}