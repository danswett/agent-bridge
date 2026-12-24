using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// Leaf 7 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, sections 5 and 8): the
// messageDelivery.mailbox setting, the proven-reader gate and the route-once decision.
public sealed class MailboxRouteTests
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly DoorbellTarget target = new(S, 42, 1234);
    readonly FakeDoors doors = new();
    readonly ProvenReaderGate readers;
    readonly DoorbellPointer pointer = new(0, 3, 7, 9, S);

    public MailboxRouteTests() => readers = new(doors);

    // Stands in for the LocalApi, CLI and MCP doors (#5932, #5933, #5935), which are not on main yet.
    sealed class FakeDoors : IInboxReaderAdverts
    {
        public event Action<InboxReaderAdvert>? Advertised;
        public event Action<DoorbellTarget>? Closed;
        public void Advertise(DoorbellTarget t, string capability = ProvenReaderGate.Capability, params string[] verbs) =>
            Advertised?.Invoke(new(t, capability, verbs.Length == 0 ? ["read"] : verbs));
        public void Close(DoorbellTarget t) => Closed?.Invoke(t);
    }

    static string Mode(string json) => HostSettings.Parse(json, "config.json").Settings.MessageDelivery.Mailbox;

    RouteDecision Route(string mode = MessageDeliverySettings.All, AgentKind agent = AgentKind.Copilot, bool fleet = true,
        MailboxHealth health = MailboxHealth.Healthy, DoorbellTarget? incarnation = null, DoorbellPointer? p = null) =>
        MailboxRouting.Decide(mode, agent, fleet, health, readers, incarnation ?? target, p ?? pointer);

    // #6344: all is the default, so a release update alone turns the doorbell on.
    [Theory]
    [InlineData("{}", "all")]
    [InlineData("""{"messageDelivery":null}""", "all")]
    [InlineData("""{"messageDelivery":{}}""", "all")]
    [InlineData("""{"messageDelivery":{"mailbox":null}}""", "all")]
    [InlineData("""{"messageDelivery":{"mailbox":"off"}}""", "off")]
    [InlineData("""{"messageDelivery":{"mailbox":"fleet"}}""", "fleet")]
    [InlineData("""{"messageDelivery":{"mailbox":"all"}}""", "all")]
    public void Setting_reads_the_three_values_and_defaults_to_all(string json, string expected)
    {
        Assert.Equal(expected, Mode(json));
        Assert.Empty(HostSettings.Parse(json, "config.json").Settings.SectionProblems);
    }

    [Theory]
    [InlineData("""{"messageDelivery":{"mailbox":"ALL"}}""")]
    [InlineData("""{"messageDelivery":{"mailbox":"on"}}""")]
    [InlineData("""{"messageDelivery":{"mailbox":true}}""")]
    [InlineData("""{"messageDelivery":{"mailbox":["all"]}}""")]
    [InlineData("""{"messageDelivery":"all"}""")]
    [InlineData("""{"messageDelivery":{"mailbox":"all","mailBox":"all"}}""")]
    public void Unknown_or_corrupt_setting_is_off_and_said(string json)
    {
        var (settings, problem) = HostSettings.Parse(json, "config.json");
        Assert.Null(problem);
        Assert.Equal(MessageDeliverySettings.Off, settings.MessageDelivery.Mailbox);
        Assert.Contains(settings.SectionProblems, p => p.Contains("messageDelivery", StringComparison.Ordinal));
    }

    // A file the host cannot trust may have said off, so the default never turns the mailbox on through it.
    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"version":999}""")]
    public void Unreadable_or_newer_file_is_off(string json) => Assert.Equal(MessageDeliverySettings.Off, Mode(json));

    [Fact]
    public void A_person_can_still_set_the_mailbox_off_at_the_machine()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-off-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Equal(MessageDeliverySettings.All, HostSettings.Load(folder).Settings.MessageDelivery.Mailbox);
            Assert.Equal(0, ConfigCommands.Run(["config", "set", "messageDelivery.mailbox", "off"], folder, TextWriter.Null, TextWriter.Null));
            Assert.Equal(MessageDeliverySettings.Off, HostSettings.Load(folder).Settings.MessageDelivery.Mailbox);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Default_on_still_types_to_a_session_without_a_proven_reader_and_to_Codex()
    {
        var mode = Mode("{}");
        Assert.Equal(new RouteDecision(MessageRoute.Typed), Route(mode: mode, fleet: false));
        Assert.Equal(MessageRoute.Typed, Route(mode: mode, agent: AgentKind.Claude).Route);
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Mailbox, Route(mode: mode, agent: AgentKind.Claude, fleet: false).Route);
        Assert.Equal(MessageRoute.Typed, Route(mode: mode, agent: AgentKind.Codex).Route);
        Assert.Equal(MessageRoute.Mailbox, Route(mode: mode, fleet: false).Route);
        Assert.Equal(MessageRoute.Typed, Route(mode: mode, incarnation: target with { Pid = 43 }).Route);
    }

    [Theory]
    [InlineData("{}", 60)]
    [InlineData("""{"messageDelivery":{"mailbox":"all","ttlMinutes":null}}""", 60)]
    [InlineData("""{"messageDelivery":{"mailbox":"all","ttlMinutes":1}}""", 1)]
    [InlineData("""{"messageDelivery":{"mailbox":"all","ttlMinutes":5}}""", 5)]
    [InlineData("""{"messageDelivery":{"mailbox":"all","ttlMinutes":10080}}""", 10080)]
    public void Ttl_setting_reads_whole_minutes_up_to_a_week_and_defaults_to_60(string json, int expected)
    {
        var settings = HostSettings.Parse(json, "config.json").Settings;
        Assert.Equal(expected, settings.MessageDelivery.TtlMinutes);
        Assert.Equal(expected, MailboxCaps.For(settings.MessageDelivery).TtlMinutes);
        Assert.Empty(settings.SectionProblems);
    }

    // As for any other bad value in the section: said, and the whole section reads as off and 60 minutes.
    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("10081")]
    [InlineData("1.5")]
    [InlineData("\"30\"")]
    [InlineData("true")]
    public void Out_of_range_or_non_integer_ttl_is_said_and_reads_as_60_with_the_mailbox_off(string ttl)
    {
        var settings = HostSettings.Parse("""{"messageDelivery":{"mailbox":"all","ttlMinutes":""" + ttl + "}}", "config.json").Settings;
        Assert.Equal((MessageDeliverySettings.Off, 60), (settings.MessageDelivery.Mailbox, settings.MessageDelivery.TtlMinutes));
        Assert.Contains(settings.SectionProblems, p => p.Contains("messageDelivery.ttlMinutes", StringComparison.Ordinal));
    }

    [Fact]
    public void Ttl_is_set_at_the_machine_and_a_bad_value_is_never_written()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-ttl-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Equal(0, ConfigCommands.Run(["config", "set", "messageDelivery.ttlMinutes", "15"], folder, TextWriter.Null, TextWriter.Null));
            Assert.Equal(1, ConfigCommands.Run(["config", "set", "messageDelivery.ttlMinutes", "0"], folder, TextWriter.Null, TextWriter.Null));
            Assert.Equal(15, HostSettings.Load(folder).Settings.MessageDelivery.TtlMinutes);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Advertised_reader_routes_to_the_mailbox_with_a_doorbell_that_keeps_the_session_id()
    {
        doors.Advertise(target);
        var decision = Route();
        Assert.Equal(MessageRoute.Mailbox, decision.Route);
        Assert.Equal($"[ab:inbox r=0 n=3 seq=m7-m9 run: agent-bridge-host inbox read --session-id {FleetSessionId.Short(S)} --through m9]", decision.Doorbell);
        Assert.Equal(pointer with { Session = FleetSessionId.Short(S)! }, Doorbell.Parse(decision.Doorbell!));
    }

    [Fact]
    public void Host_capability_or_launch_record_without_a_reader_registration_keeps_the_typed_route()
    {
        Assert.Equal(new RouteDecision(MessageRoute.Typed), Route());
        doors.Advertise(target, "inbox-reader v2");
        doors.Advertise(target, ProvenReaderGate.Capability, "show");
        doors.Advertise(target, "inbox-reader");
        Assert.False(readers.Proven(target));
        Assert.Equal(MessageRoute.Typed, Route().Route);
    }

    // Chief S54: a Claude Code session with a proven reader gets the doorbell and mailbox as Copilot does; Codex and the rest stay typed.
    [Fact]
    public void Claude_with_a_proven_reader_gets_the_mailbox_and_other_agents_keep_the_typed_route()
    {
        Assert.Equal(MessageRoute.Typed, Route(agent: AgentKind.Claude).Route);
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Mailbox, Route(agent: AgentKind.Claude).Route);
        Assert.Equal(MessageRoute.Typed, Route(mode: MessageDeliverySettings.Fleet, agent: AgentKind.Claude, fleet: false).Route);
        Assert.Equal(MessageRoute.Typed, Route(agent: AgentKind.Codex).Route);
        Assert.Equal(MessageRoute.Typed, Route(agent: AgentKind.Unknown).Route);
    }

    [Fact]
    public void Off_or_fleet_mode_for_a_session_not_fleet_launched_keeps_the_typed_route()
    {
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Typed, Route(mode: MessageDeliverySettings.Off).Route);
        Assert.Equal(MessageRoute.Typed, Route(mode: "bogus").Route);
        Assert.Equal(MessageRoute.Typed, Route(mode: MessageDeliverySettings.Fleet, fleet: false).Route);
        Assert.Equal(MessageRoute.Mailbox, Route(mode: MessageDeliverySettings.Fleet, fleet: true).Route);
        Assert.Equal(MessageRoute.Mailbox, Route(mode: MessageDeliverySettings.All, fleet: false).Route);
    }

    [Fact]
    public void Migration_never_runs_while_the_setting_excludes_the_session()
    {
        doors.Advertise(target);
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.Off, AgentKind.Copilot, true, MailboxHealth.Healthy, readers, target));
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.Fleet, AgentKind.Copilot, false, MailboxHealth.Healthy, readers, target));
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.All, AgentKind.Codex, true, MailboxHealth.Healthy, readers, target));
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.All, AgentKind.Copilot, true, MailboxHealth.MailboxUnavailable, readers, target));
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.All, AgentKind.Copilot, true, MailboxHealth.Healthy, readers, target with { Pid = 43 }));
        Assert.True(MailboxRouting.MayMigrate(MessageDeliverySettings.All, AgentKind.Copilot, true, MailboxHealth.Healthy, readers, target));
    }

    [Fact]
    public void A_changed_incarnation_or_a_closed_reader_gets_nothing()
    {
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Typed, Route(incarnation: target with { Pid = 43 }).Route);
        Assert.Equal(MessageRoute.Typed, Route(incarnation: target with { StartedAt = 1235 }).Route);
        doors.Close(target with { Pid = 43 });
        Assert.True(readers.Proven(target));
        doors.Close(target);
        Assert.False(readers.Proven(target));
        Assert.Equal(MessageRoute.Typed, Route().Route);
    }

    [Fact]
    public void A_doorbell_naming_another_session_or_one_that_cannot_be_typed_keeps_the_typed_route_and_backlog()
    {
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Typed, Route(p: pointer with { Session = "1f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b" }).Route);
        var other = new DoorbellTarget("not-a-uuid", 42, 1234);
        doors.Advertise(other);
        Assert.Equal(new RouteDecision(MessageRoute.Typed), Route(incarnation: other, p: pointer with { Session = "not-a-uuid" }));
        Assert.False(MailboxRouting.MayMigrate(MessageDeliverySettings.All, AgentKind.Copilot, true, MailboxHealth.Healthy, readers, other));
    }

    [Fact]
    public void Mailbox_parts_unavailable_falls_back_to_typed_but_a_shared_store_refusal_refuses_both_routes()
    {
        doors.Advertise(target);
        Assert.Equal(MessageRoute.Typed, Route(health: MailboxHealth.MailboxUnavailable).Route);
        Assert.Equal(new RouteDecision(MessageRoute.Refused), Route(health: MailboxHealth.SharedRefuses));
        Assert.Equal(new RouteDecision(MessageRoute.Refused), Route(mode: MessageDeliverySettings.Off, health: MailboxHealth.SharedRefuses));
    }
}
