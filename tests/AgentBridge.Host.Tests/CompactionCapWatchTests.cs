using AgentBridge.Host;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #10391 S1: the host, not the agent, watches the compaction cap, and what it saw outlives a restart.
public sealed class CompactionCapWatchTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-compaction-cap-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
    readonly List<string> changed = [];
    readonly List<string> lines = [];
    readonly List<(string To, string Text)> sent = [];
    Func<string, bool> takes = _ => true;
    IReadOnlyList<string> roles = ["chief", "engineering-lead"];
    readonly Dictionary<string, string[]> seats = new() { ["chief"] = ["c"] };

    public void Dispose() => Directory.Delete(folder, true);

    string Ledger => Path.Combine(folder, CompactionCapWatch.FileName);

    CompactionCapWatch Watch() => new(Ledger, time, lines.Add) { Changed = id => { changed.Add(id); return Task.CompletedTask; } };

    // S2a: host mail to a local session (true when taken) and the configured lead roles, each seated by a live local session or not.
    CompactionCapWatch Mailing()
    {
        var watch = Watch();
        watch.Send = (to, text) => { sent.Add((to, text)); return Task.FromResult(takes(to)); };
        watch.AlertRoles = () => roles;
        watch.Seats = role => seats.GetValueOrDefault(role) ?? [];
        return watch;
    }

    Session At(string id, int? compactions, SessionStatus status = SessionStatus.Working, DriverKind? driver = DriverKind.Person) => new()
    {
        Id = id, Agent = AgentKind.Copilot, Status = status, StatusSince = time.GetUtcNow(), UpdatedAt = time.GetUtcNow(),
        Driver = driver, Activity = new() { Compactions = compactions },
    };

    // #10507: of the three ways a send ends pending, only a busy inbox took nothing, so only it is tried again; a held alert retried under a
    // new request id would arrive once per retry. Each comes from its source, so a renamed code fails here.
    [Fact]
    public void Only_a_busy_inbox_leaves_an_alert_untaken_and_a_held_or_laned_one_counts_as_taken()
    {
        static bool? Taken(AgentBridge.Host.Lite.LiteDelivery d) => CompactionCapWatch.RemoteTaken(new(d.Outcome!.Value, d.Code, "r")).Taken;
        Assert.False(Taken(AgentBridge.Host.Lite.LiteDeliver.FromInbox(new ReplyResult(AnswerOutcome.Busy, "account-mismatch"))));
        Assert.True(Taken(AgentBridge.Host.Lite.LiteDeliver.FromInbox(new ReplyResult(AnswerOutcome.Queued, "inbox:queued"))));
        Assert.True(Taken(AgentBridge.Host.Lite.LiteDeliver.FromLane(new(DeliveryOfferState.Pending, "Memory only; not durable acceptance."))));
        Assert.True(CompactionCapWatch.RemoteTaken(new(AgentBridge.Host.Lite.LiteKind.Pending, AgentBridge.Host.Lite.AgentLiteSender.HeldText, "r")).Taken);
        Assert.True(CompactionCapWatch.RemoteTaken(new(AgentBridge.Host.Lite.LiteKind.Pending, AgentBridge.Host.Lite.AgentLiteSender.HostUpdating, "r")).Taken);
        Assert.False(CompactionCapWatch.RemoteTaken(new(AgentBridge.Host.Lite.LiteKind.Unconfirmed, null, "r")).Taken);
    }

    [Fact]
    public async Task The_cap_is_flagged_once_it_is_reached_and_not_before()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 14), At("b", null)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal(new CompactionCap(15, 15, "reached", time.GetUtcNow()), watch.Get("a"));
        Assert.Equal(["a"], changed);
    }

    [Fact]
    public async Task A_compaction_past_the_cap_is_never_silent_and_updates_the_count()
    {
        var watch = Watch();
        var first = time.GetUtcNow();
        await watch.SweepAsync([At("a", 16)]);
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 17)]);
        Assert.Equal(new CompactionCap(17, 15, "reached", first), watch.Get("a"));
        Assert.Equal(["a", "a"], changed);
    }

    [Fact]
    public async Task A_restarted_host_keeps_what_it_saw_and_does_not_act_again()
    {
        var first = time.GetUtcNow();
        await Watch().SweepAsync([At("a", 15)]);
        time.Advance(TimeSpan.FromHours(1));
        changed.Clear();
        var restarted = Watch();
        Assert.Equal(new CompactionCap(15, 15, "reached", first), restarted.Get("a"));
        await restarted.SweepAsync([At("a", 15)]);
        Assert.Empty(changed);
        Assert.Equal(first, restarted.Get("a")!.At);
    }

    [Fact]
    public async Task An_ending_session_seen_first_past_the_cap_is_not_acted_on()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 30, SessionStatus.Ending)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public async Task An_unreadable_ledger_acts_on_nothing_and_says_so()
    {
        File.WriteAllText(Ledger, "{not json");
        var watch = Watch();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Null(watch.Get("a"));
        Assert.Empty(changed);
        Assert.Equal("{not json", File.ReadAllText(Ledger));
        Assert.Contains(lines, l => l.Contains(CompactionCapWatch.FileName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_long_capped_session_missing_from_one_sweep_is_not_forgotten_and_acted_on_again()
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 15)]);
        var first = time.GetUtcNow();
        time.Advance(TimeSpan.FromDays(29));
        await watch.SweepAsync([At("a", 15)]);
        time.Advance(TimeSpan.FromDays(2));
        await watch.SweepAsync([]);
        changed.Clear();
        var restarted = Watch();
        await restarted.SweepAsync([At("a", 15)]);
        Assert.Equal(first, restarted.Get("a")?.At);
        Assert.Empty(changed);
    }

    [Theory]
    [InlineData(DriverKind.Person)]
    [InlineData(DriverKind.Agent)]
    [InlineData(null)]
    public async Task Person_and_agent_driven_sessions_are_both_flagged(DriverKind? driver)
    {
        var watch = Watch();
        await watch.SweepAsync([At("a", 15, driver: driver)]);
        Assert.Equal("reached", watch.Get("a")?.Action);
    }

    [Fact]
    public async Task An_agent_driven_session_at_the_cap_is_told_to_hand_over_then_its_seated_lead_is_alerted()
    {
        var watch = Mailing();
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent), At("c", 2)]);
        Assert.Equal(["a", "c"], sent.Select(m => m.To));
        Assert.Contains("handover", sent[0].Text, StringComparison.Ordinal);
        Assert.Contains("session a ", sent[1].Text, StringComparison.Ordinal);
        Assert.Contains("told", sent[1].Text, StringComparison.Ordinal);
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
        Assert.Equal(CompactionCapWatch.Alerted, Watch().Get("a")?.Action);
        Assert.Contains(lines, l => l.Contains("no local seat for role engineering-lead", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(DriverKind.Person)]
    [InlineData(null)]
    public async Task A_session_not_driven_by_an_agent_is_never_told_but_its_lead_is_alerted(DriverKind? driver)
    {
        var watch = Mailing();
        await watch.SweepAsync([At("a", 15, driver: driver)]);
        Assert.Equal(["c"], sent.Select(m => m.To));
        Assert.Contains("not told", sent[0].Text, StringComparison.Ordinal);
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
    }

    [Fact]
    public async Task A_tell_not_taken_is_not_marked_and_is_tried_again_after_five_minutes()
    {
        var watch = Mailing();
        takes = _ => false;
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        Assert.Equal("reached", watch.Get("a")?.Action);
        time.Advance(TimeSpan.FromMinutes(1));
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        Assert.Equal(["a", "c"], sent.Select(m => m.To));
        takes = _ => true;
        time.Advance(TimeSpan.FromMinutes(4));
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        Assert.Equal(["a", "c", "a", "c"], sent.Select(m => m.To));
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
    }

    [Fact]
    public async Task A_restarted_host_neither_tells_nor_alerts_again()
    {
        await Mailing().SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        sent.Clear();
        time.Advance(TimeSpan.FromMinutes(10));
        await Mailing().SweepAsync([At("a", 16, driver: DriverKind.Agent)]);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task With_no_local_seat_for_any_listed_role_the_alert_is_unrouted_and_says_why()
    {
        seats.Clear();
        var watch = Mailing();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Empty(sent);
        Assert.Equal(CompactionCapWatch.AlertUnrouted, watch.Get("a")?.Action);
        Assert.Contains(lines, l => l.Contains("no local seat for role chief", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("no local seat for role engineering-lead", StringComparison.Ordinal));
    }

    // S2b (#10434): a role with no holder here is alerted through its seat, wherever its holder runs.
    readonly List<(string Role, string Capped)> remote = [];
    Func<string, (bool? Taken, string Why)> answers = _ => (true, "");
    CompactionCapWatch Relaying()
    {
        var watch = Mailing();
        watch.Remote = (role, capped, text) => { remote.Add((role, capped)); sent.Add((role, text)); return Task.FromResult(answers(role)); };
        return watch;
    }

    [Fact]
    public async Task A_role_with_no_local_seat_is_alerted_through_its_seat_on_another_host()
    {
        var watch = Relaying();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal([("engineering-lead", "a")], remote);
        Assert.Equal(["c", "engineering-lead"], sent.Select(m => m.To));
        Assert.Contains("reached 15 compactions", sent[1].Text, StringComparison.Ordinal);
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
        Assert.DoesNotContain(lines, l => l.Contains("engineering-lead", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_role_held_nowhere_is_unrouted_and_says_why()
    {
        seats.Clear();
        answers = role => (null, $"fleet.find role {role} has no holder");
        var watch = Relaying();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal(CompactionCapWatch.AlertUnrouted, watch.Get("a")?.Action);
        Assert.Contains(lines, l => l.Contains("no seat holder for role chief here or on another host (fleet.find role chief has no holder)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_alert_another_host_did_not_take_is_tried_again_until_it_lands()
    {
        answers = _ => (false, "that machine is offline");
        var watch = Relaying();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal("reached", watch.Get("a")?.Action);
        Assert.Contains(lines, l => l.Contains("that machine is offline", StringComparison.Ordinal));
        answers = _ => (true, "");
        time.Advance(CompactionCapWatch.RetryEvery);
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal(2, remote.Count);
        Assert.Equal(["c", "engineering-lead", "engineering-lead"], sent.Select(m => m.To));
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
    }

    // #10484: the watch runs from early in startup, before its routes are wired; a sweep then must not make a final unrouted call.
    [Fact]
    public async Task A_sweep_before_the_host_finishes_wiring_its_routes_alerts_nobody_and_keeps_the_cap_reached()
    {
        var watch = Mailing();
        watch.Ready = false;
        await watch.SweepAsync([At("a", 15)]);
        Assert.Empty(sent);
        Assert.Equal("reached", watch.Get("a")?.Action);
        watch.Remote = (role, capped, text) => { sent.Add((role, text)); return Task.FromResult<(bool?, string)>((true, "")); };
        watch.Ready = true;
        await watch.SweepAsync([At("a", 15)]);
        Assert.Equal(["c", "engineering-lead"], sent.Select(m => m.To));
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("a")?.Action);
    }

    [Fact]
    public async Task With_no_alert_roles_set_the_alert_is_unrouted_and_says_why()
    {
        roles = [];
        var watch = Mailing();
        await watch.SweepAsync([At("a", 15)]);
        Assert.Empty(sent);
        Assert.Equal(CompactionCapWatch.AlertUnrouted, watch.Get("a")?.Action);
        Assert.Contains(lines, l => l.Contains("agents.compactionCapAlert", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_capped_lead_is_told_but_never_alerted_about_itself()
    {
        var watch = Mailing();
        await watch.SweepAsync([At("c", 15, driver: DriverKind.Agent)]);
        Assert.Equal(["c"], sent.Select(m => m.To));
        Assert.Equal(CompactionCapWatch.AlertUnrouted, watch.Get("c")?.Action);
    }

    [Fact]
    public async Task A_session_ending_or_gone_before_its_retry_is_not_told()
    {
        var watch = Mailing();
        takes = _ => false;
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        takes = _ => true;
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 15, SessionStatus.Ending, DriverKind.Agent)]);
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([]);
        Assert.Equal(["a", "c"], sent.Select(m => m.To));
        Assert.Equal("reached", watch.Get("a")?.Action);
    }

    [Fact]
    public async Task A_capped_lead_does_not_hide_another_session_holding_its_role()
    {
        seats["chief"] = ["c", "c2"];
        var watch = Mailing();
        await watch.SweepAsync([At("c", 15)]);
        Assert.Equal(["c2"], sent.Select(m => m.To));
        Assert.Equal(CompactionCapWatch.Alerted, watch.Get("c")?.Action);
    }

    [Fact]
    public async Task A_tell_not_taken_still_alerts_the_lead_at_once_and_is_tried_until_it_lands()
    {
        var watch = Mailing();
        takes = to => to != "a";
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        Assert.Equal(["a", "c"], sent.Select(m => m.To));
        Assert.Contains("could not be told", sent[1].Text, StringComparison.Ordinal);
        Assert.Equal((CompactionCapWatch.Alerted, (bool?)false), (watch.Get("a")?.Action, watch.Get("a")?.Told));
        takes = _ => true;
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        Assert.Equal(["a", "c", "a"], sent.Select(m => m.To));
        Assert.Equal((CompactionCapWatch.Alerted, (bool?)true), (Watch().Get("a")?.Action, Watch().Get("a")?.Told));
    }

    [Fact]
    public async Task A_landed_tell_is_kept_when_a_person_takes_the_session_over_before_the_alert_lands()
    {
        var watch = Mailing();
        takes = to => to != "c";
        await watch.SweepAsync([At("a", 15, driver: DriverKind.Agent)]);
        takes = _ => true;
        time.Advance(TimeSpan.FromMinutes(5));
        await watch.SweepAsync([At("a", 15, driver: null)]);
        Assert.Equal(["a", "c", "c"], sent.Select(m => m.To));
        Assert.Contains("was told", sent[2].Text, StringComparison.Ordinal);
        Assert.Equal((CompactionCapWatch.Alerted, (bool?)true), (watch.Get("a")?.Action, watch.Get("a")?.Told));
    }
}