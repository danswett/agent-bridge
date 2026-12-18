using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetPublisherTests
{
    readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);
    readonly Source source = new();
    readonly List<JsonElement> sent = [];
    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true), InlineData(true, true)]
    public async Task Lane_errors_are_closed_and_negotiated_not_idle(bool admitted, bool fieldObservedAt)
    {
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Errored,
            QueueDeferral = new("composerNotEmpty", time.GetUtcNow(), time.GetUtcNow(), 0, false) { LaneError = "foreign-draft" } }];
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        await publication.PollAsync(Put, relaySupportsLaneErrors: admitted, relaySupportsFieldObservedAt: fieldObservedAt);
        var item = Published(sent[^1])[0];
        Assert.Equal(admitted ? "errored" : "waiting", item.GetProperty("state").GetString());
        Assert.Equal(admitted, item.TryGetProperty("error", out var error));
        Assert.Equal(fieldObservedAt, RosterFieldObservedAt.Read(item) is not null);
        if (admitted) { Assert.True(LaneErrors.Valid(error)); Assert.NotNull(SessionEvidence.Read(item)); }
        Assert.False(LaneErrors.Valid(JsonSerializer.SerializeToElement(new { kind = "not-responding", code = "lane-parked", reason = "prompt text" })));
    }
    [Theory]
    [InlineData(0, 16384)]
    [InlineData(65536, 65536)]
    [InlineData(98304, 98304)]
    [InlineData(int.MaxValue, 98304)]
    public async Task Publication_uses_this_connections_budget_and_downgrades_on_reconnect(int advertised, int budget)
    {
        source.Sessions = Enumerable.Range(1, 64).Select(i => NewSession(i) with
        { Owner = new() { State = SessionEvidenceState.Known, Principal = new string('p', 128) } }).ToList();
        var publication = new FleetPublication(source, "machine", share: true, name: _ => new string('n', 64), time: time);
        Assert.True(await publication.PollAsync(Put, relayRecordMaxBytes: advertised));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(sent[^1].GetRawText()), 1, budget);
        Assert.Equal(budget == 16384, sent[^1].GetProperty("truncated").GetBoolean());
        Assert.Equal(budget >= 65536, Published(sent[^1]).Length == 64);
        Assert.True(await publication.PollAsync(Put, force: true));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(sent[^1].GetRawText()), 1, 16384);
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData("{}", true, false)]
    [InlineData("{\"fleet\":{\"share\":false}}", false, false)]
    [InlineData("{\"fleet\":{\"share\":true}}", true, false)]
    [InlineData("{\"fleet\":{\"share\":null}}", false, true)]
    [InlineData("{\"fleet\":false}", false, true)]
    [InlineData("{\"version\":999}", false, true)]
    [InlineData("broken", false, true)]
    public void Sharing_is_explicit_and_unreadable_settings_never_enable_it(string json, bool share, bool problem)
    {
        var parsed = HostSettings.Parse(json, "config.json");
        Assert.Equal(share, parsed.Settings.FleetShare);
        Assert.Equal(problem, parsed.Problem is not null);
    }

    [Fact]
    public void The_existing_config_command_can_disable_sharing_and_rejects_an_invalid_value()
    {
        using var fixture = new Fixture();
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "fleet.share", "false"], fixture.Root, output, error));
        Assert.False(HostSettings.Load(fixture.Root).Settings.FleetShare);
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "fleet.share", "maybe"], fixture.Root, output, error));
        Assert.False(HostSettings.Load(fixture.Root).Settings.FleetShare);
    }

    [Fact]
    public async Task Connection_publication_is_immediate_reconnect_keeps_sequence_and_disconnect_stops_the_loop()
    {
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        for (var i = 1; i <= 2; i++)
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = publication.RunAsync(Put, disconnected.Task);
            Assert.Equal(i, sent.Count);
            Assert.Equal(i, sent[^1].GetProperty("seq").GetInt64());
            Assert.Equal("published", publication.Status.Result);
            disconnected.SetResult();
            await TestTimeoutDiagnostics.WaitAsync(run, TimeSpan.FromSeconds(5));
        }
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(2, sent.Count);
        Assert.Single(sent.Select(r => r.GetProperty("epoch").GetString()).Distinct());
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication.RunAsync(Put, Task.Delay(Timeout.Infinite), stop.Token));
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public async Task Sharing_off_clears_the_roster_even_during_a_hold_but_sharing_on_keeps_the_rows_and_never_claims_false_absence()
    {
        source.Held = new DiscoveryHeld("private reason", [AgentKind.Copilot]);
        var off = new FleetPublication(source, "machine", share: false, time: time);
        Assert.True(await off.PollAsync(Put));
        Assert.Empty(Assert.Single(sent).GetProperty("sessions").EnumerateArray());
        Assert.Equal("sharing-off", off.Status.Result);
        var on = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await on.PollAsync(Put));
        Assert.Equal("discovery-held", on.Status.Result);
        Assert.Equal(source.Sessions.Count, sent[^1].GetProperty("sessions").GetArrayLength());
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
        source.BeforeSnapshot = () => source.Held = null;
        Assert.True(await on.PollAsync(Put, force: true));
        Assert.Equal("discovery-held", on.Status.Result);
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
        source.BeforeSnapshot = null;
        Assert.True(await on.PollAsync(Put));
        Assert.Equal("published", on.Status.Result);
        Assert.Equal(source.Sessions.Count, sent[^1].GetProperty("sessions").GetArrayLength());
    }

    [Fact]
    public async Task Sustained_failures_back_off_monotonically_cap_at_thirty_seconds_and_reset_on_success()
    {
        var logs = new List<string>();
        var clock = new SteppedClock(time);
        var publication = new FleetPublication(source, "machine", share: true, time: clock, log: logs.Add);
        var calls = 0;
        Task Fail(JsonElement _, CancellationToken ct) { calls++; throw new IOException("private prompt path token"); }
        foreach (var seconds in new[] { 2, 4, 8, 16, 30, 30 })
        {
            Assert.False(await publication.PollAsync(Fail, force: true));
            Assert.Equal("failed", publication.Status.Result);
            Assert.Equal(clock.GetUtcNow().AddSeconds(seconds), publication.Status.NextRetry);
            var before = calls;
            clock.Step += TimeSpan.FromDays(1);
            Assert.False(await publication.PollAsync(Fail, force: true));
            time.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.False(await publication.PollAsync(Fail));
            Assert.Equal(before, calls);
            time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.True(await publication.PollAsync(Put));
        Assert.Equal(0, publication.Status.Failures);
        Assert.Null(publication.Status.NextRetry);
        Assert.DoesNotContain("private", string.Join("|", logs));
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_bad_id_is_skipped_counted_in_host_status_and_does_not_refuse_healthy_sessions()
    {
        using var fixture = new Fixture();
        source.Sessions.Add(NewSession(4) with { Id = "bad-id" });
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put));
        Assert.Equal(3, Assert.Single(sent).GetProperty("sessions").GetArrayLength());
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = fixture.Root, Version = "0.1.0", Running = new(false),
            Machine = new("machine", "Fixture", "windows", "0.1.0"), FleetPublication = () => publication.Status,
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => { }, Stop = () => { }, Restart = () => { },
        });
        Assert.Equal(1, control.Status().FleetPublication?.SkippedInvalidIds);
        time.Advance(TimeSpan.FromSeconds(2));
        source.Sessions.RemoveAt(3);
        await publication.PollAsync(Put);
        Assert.Equal(0, control.Status().FleetPublication?.SkippedInvalidIds);
    }

    [Fact]
    public async Task Oversized_snapshots_report_explicit_refusal_and_back_off_without_ending_the_connection()
    {
        // Valid session fields are bounded; oversize the fixture header to reach the defensive byte guard.
        var publication = new FleetPublication(source, new string('m', 16 * 1024), share: true, time: time);
        Assert.False(await publication.PollAsync(Put));
        Assert.Equal(("failed", "invalid-snapshot", 1), (publication.Status.Result, publication.Status.Failure, publication.Status.Failures));
        Assert.Equal(time.GetUtcNow().AddSeconds(2), publication.Status.NextRetry);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = publication.RunAsync(Put, disconnected.Task);
        try
        {
            Assert.False(run.IsCompleted);
            Assert.False(await publication.PollAsync(Put, force: true));
            Assert.Equal(1, publication.Status.Failures);
            Assert.Empty(sent);
        }
        finally
        {
            disconnected.SetResult();
            await TestTimeoutDiagnostics.WaitAsync(run, TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task All_usable_ids_are_published_and_invalid_ids_are_counted_separately()
    {
        source.Sessions = Enumerable.Range(1, 65).Select(NewSession).ToList();
        source.Sessions.Add(NewSession(66) with { Id = "bad-id" });
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put, relaySupportsPages: true));
        var record = Assert.Single(sent);
        Assert.False(record.GetProperty("truncated").GetBoolean());
        Assert.False(record.TryGetProperty("total", out _));
        Assert.Equal(65, record.GetProperty("sessions").GetArrayLength());
        Assert.Equal(1, publication.Status.SkippedInvalidIds);
    }

    Task Put(JsonElement record, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Publishing_includes_unnamed_sessions_but_never_transcript_or_workspace_names()
    {
        var publisher = new FleetPublisher(source, "machine", id => id == source.Sessions[0].Id ? "SG Builder" : "<private>", time);
        Assert.True(await publisher.PublishAsync(Put));
        var record = Assert.Single(sent);
        Assert.Equal(["at", "epoch", "machine", "seq", "sessions", "truncated", "v"], Fields(record));
        var sessions = record.GetProperty("sessions").EnumerateArray().ToArray();
        Assert.Equal(source.Sessions.Count, sessions.Length);
        Assert.Single(sessions, s => s.TryGetProperty("name", out _));
        Assert.All(sessions, s => Assert.Subset(new HashSet<string> { "id", "node", "name", "state", "since" }, Fields(s).ToHashSet()));
        Assert.DoesNotContain("private", record.GetRawText());
        Assert.False(record.TryGetProperty("sig", out _));
    }

    // Guards check the roster name exactly, and a title is whatever a person or an agent wrote.
    [Fact]
    public async Task A_session_title_never_reaches_the_roster_name()
    {
        source.Sessions = [.. source.Sessions.Select((s, i) => s with { Title = $"SG Title {i}" })];
        var named = source.Sessions[0].Id;
        var publisher = new FleetPublisher(source, "machine", id => id == named ? "SG Builder" : null, time);
        Assert.True(await publisher.PublishAsync(Put));
        source.Sessions[0] = source.Sessions[0] with { Title = "SG Quality" };
        Assert.True(await publisher.PublishAsync(Put, force: true));

        foreach (var record in sent)
        {
            var sessions = record.GetProperty("sessions").EnumerateArray();
            Assert.Equal("SG Builder", Assert.Single(sessions, s => s.TryGetProperty("name", out _)).GetProperty("name").GetString());
            Assert.DoesNotContain("SG Title", record.GetRawText());
            Assert.DoesNotContain("SG Quality", record.GetRawText());
        }
    }

    [Fact]
    public async Task Changes_publish_without_a_second_floor_heartbeats_refresh_and_reconnect_preserves_sequence()
    {
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put));
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        time.Advance(TimeSpan.FromMilliseconds(75));
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray(), s => s.GetProperty("state").GetString() == "working");
        time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(await publisher.PublishAsync(Put));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publisher.PublishAsync(Put));
        Assert.True(await publisher.PublishAsync(Put, force: true));
        Assert.Equal([1L, 2L, 3L, 4L], sent.Select(r => r.GetProperty("seq").GetInt64()));
        Assert.Single(sent.Select(r => r.GetProperty("epoch").GetString()).Distinct());
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put));
        Assert.NotEqual(sent[0].GetProperty("epoch").GetString(), sent[^1].GetProperty("epoch").GetString());
    }

    // Stuck-prompt evidence, owner decision A1 (fleet-session-registry.md, "Host-side evidence producer"): attention, openAsks and observedAt from
    // state the host already holds, sent only to a relay that advertises it, never guessed.
    internal static Question Ask(QuestionKind kind, int? waiting = null) => new()
    { Id = "q1", Kind = kind, Message = "private question text", AskedAt = Fixture.T0, Waiting = waiting };

    static JsonElement[] Published(JsonElement record) => record.GetProperty("sessions").EnumerateArray().ToArray();

    [Fact]
    public async Task Evidence_is_published_only_to_a_relay_that_advertises_it()
    {
        source.Sessions[0] = source.Sessions[0] with { Question = Ask(QuestionKind.Form) };
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put));
        Assert.All(Published(sent[^1]), s => Assert.All(new[] { "attention", "openAsks", "observedAt" }, n => Assert.False(s.TryGetProperty(n, out _), n)));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true));
        Assert.All(Published(sent[^1]), s => Assert.All(new[] { "attention", "openAsks", "observedAt" }, n => Assert.True(s.TryGetProperty(n, out _), n)));
    }

    [Fact]
    public async Task Attention_is_none_question_or_unknown_never_guessed_and_open_asks_count_the_waiting_prompts()
    {
        source.Sessions = Enumerable.Range(1, 5).Select(NewSession).ToList();
        source.Sessions[0] = source.Sessions[0] with { Question = Ask(QuestionKind.Form) };
        source.Sessions[1] = source.Sessions[1] with { Question = Ask(QuestionKind.Approval, waiting: 3) };
        source.Sessions[2] = source.Sessions[2] with { Attention = new Attention { Kind = AttentionKind.SignInNeeded, Since = Fixture.T0 } };
        source.Sessions[3] = source.Sessions[3] with { WaitingOn = "sub-agent" };
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, relaySupportsEvidence: true));
        var byId = Published(sent[^1]).ToDictionary(s => s.GetProperty("id").GetString()!);
        (string? Kind, int Asks) Of(int i)
        {
            var s = byId[HaContract.NodeId(source.Sessions[i].Id)["agent_bridge_".Length..]];
            return (s.GetProperty("attention").GetProperty("kind").GetString(), s.GetProperty("openAsks").GetInt32());
        }
        Assert.Equal(("question", 1), Of(0));
        // An approval is not mapped in this change: it is published as unknown, with its waiting count.
        Assert.Equal(("unknown", 3), Of(1));
        // A sign-in or error wait has no kind in the registry's vocabulary: unknown, not none.
        Assert.Equal(("unknown", 0), Of(2));
        Assert.Equal(("question", 1), Of(3));
        Assert.Equal(("none", 0), Of(4));
        Assert.DoesNotContain("private question text", sent[^1].GetRawText());
        Assert.Equal(["kind"], Fields(Published(sent[^1])[0].GetProperty("attention")));
    }

    [Fact]
    public async Task Observed_at_is_the_publish_time_and_is_refreshed_by_the_existing_twenty_second_republish_but_never_triggers_one()
    {
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsEvidence: true));
        var first = Published(sent[^1])[0].GetProperty("observedAt").GetString();
        Assert.Equal(time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), first);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await publisher.PublishAsync(Put, relaySupportsEvidence: true));
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsEvidence: true));
        var later = Published(sent[^1])[0].GetProperty("observedAt").GetString();
        Assert.NotEqual(first, later);
        Assert.Equal(time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), later);
    }

    [Fact]
    public async Task A_full_record_with_evidence_fits_the_limit_and_the_relay_accepts_it()
    {
        source.Sessions = Enumerable.Range(1, 64).Select(i => NewSession(i) with { Question = Ask(QuestionKind.Form) }).ToList();
        var registry = new SessionRegistry(time);
        Assert.True(await new FleetPublisher(source, "machine", _ => new string('+', 64), time).PublishAsync((record, _) =>
        {
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(record.GetRawText()), 1, 16 * 1024);
            Assert.Null(registry.Put("account", "machine", record));
            sent.Add(record);
            return Task.CompletedTask;
        }, relaySupportsEvidence: true));
        Assert.All(Published(sent[^1]), s => Assert.Equal("question", s.GetProperty("attention").GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_session_that_ends_is_published_at_once_and_is_never_lost_to_a_hold_or_a_failed_put()
    {
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put));
        source.Sessions.RemoveAt(0);
        time.Advance(TimeSpan.FromMilliseconds(500));
        source.Held = new DiscoveryHeld("discovery incomplete", [AgentKind.Copilot]);
        Assert.True(await publisher.PublishAsync(Put));
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
        source.Held = null;
        await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync((_, _) => throw new IOException("put failed")));
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Equal(source.Sessions.Count, sent[^1].GetProperty("sessions").GetArrayLength());
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        Assert.True(await publisher.PublishAsync(Put));
    }

    [Fact]
    public async Task Every_state_change_is_kept_and_a_hold_never_publishes_false_absence()
    {
        source.Sessions = Enumerable.Range(1, 65).Select(NewSession).ToList();
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsPages: true));
        Assert.False(sent[^1].GetProperty("truncated").GetBoolean());
        Assert.False(sent[^1].TryGetProperty("total", out _));
        Assert.Equal(65, sent[^1].GetProperty("sessions").GetArrayLength());
        Assert.Equal(source.Sessions[^1].StatusSince, sent[^1].GetProperty("sessions")[0].GetProperty("since").GetDateTimeOffset());
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(sent[^1].GetRawText()) <= RosterFields.MaxRecordBytes);
        source.Held = new DiscoveryHeld("discovery incomplete", [AgentKind.Copilot]);
        source.Sessions.Clear();
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Empty(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.True(sent[^1].GetProperty("truncated").GetBoolean());
        Assert.False(sent[^1].TryGetProperty("total", out _));
        Assert.True(await publisher.PublishAsync(Put, share: false));
        Assert.Empty(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.False(sent[^1].GetProperty("truncated").GetBoolean());
        Assert.False(sent[^1].TryGetProperty("total", out _));
    }

    [Fact]
    public async Task Failed_publication_is_explicit_not_cached_as_success_and_cancellation_stops_before_sending()
    {
        var publisher = new FleetPublisher(source, "machine", time: time);
        var error = await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync((_, _) => throw new IOException("registry publication failed")));
        Assert.Contains("registry publication failed", error.Message);
        Assert.True(await publisher.PublishAsync(Put));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.PublishAsync(Put, force: true, ct: stop.Token));
        Assert.Single(sent);
    }

    [Fact]
    public async Task A_host_that_stops_publishing_drops_out_after_the_relays_sixty_second_expiry()
    {
        var registry = new SessionRegistry(time);
        var publisher = new FleetPublisher(source, "machine", time: time);
        Assert.True(await publisher.PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Task.CompletedTask;
        }));
        Assert.Equal(3, (await new Roster(registry).ReadAsync(default)).Sum(m => m.Sessions.Count));
        time.Advance(TimeSpan.FromSeconds(61));
        var expired = Assert.Single(await new Roster(registry).ReadAsync(default));
        Assert.False(expired.Online);
        Assert.Empty(expired.Sessions);
    }

    [Fact]
    public async Task A_hold_on_one_agent_keeps_the_heartbeat_health_and_every_row_findable_and_marks_the_record_partial()
    {
        var registry = new SessionRegistry(time);
        var claude = NewSession(4) with { Agent = AgentKind.Claude };
        source.Sessions.Add(claude);
        source.Held = new DiscoveryHeld("discovery incomplete", [AgentKind.Claude]);
        var publisher = new FleetPublisher(source, "machine", time: time, health: at => new MachineHealth(new HealthObservation("1.2.3", at), null));
        async Task Relay(JsonElement record, CancellationToken ct)
        {
            await Put(record, ct);
            Assert.Null(registry.Put("account", "machine", record));
        }
        Assert.True(await publisher.PublishAsync(Relay, relaySupportsHealth: true));
        time.Advance(TimeSpan.FromSeconds(61));
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working, StatusSince = time.GetUtcNow() };
        Assert.True(await publisher.PublishAsync(Relay, relaySupportsHealth: true));
        var machine = Assert.Single(await new Roster(registry).ReadAsync(default));
        Assert.True(machine.Online);
        Assert.True(machine.Truncated);
        Assert.Equal(4, machine.Sessions.Count);
        var record = sent[^1];
        Assert.True(record.GetProperty("truncated").GetBoolean());
        Assert.False(record.TryGetProperty("total", out _));
        Assert.Equal("1.2.3", record.GetProperty("health").GetProperty("hostVersion").GetProperty("value").GetString());
        // The held kind's live session stays published, so an exact-ID find of it is found, not incomplete.
        Assert.Contains(Published(record), s => s.GetProperty("node").GetString() == HaContract.NodeId(claude.Id));
        Assert.Equal("working", Published(record)[0].GetProperty("state").GetString());
    }

    [Fact, Trait("Category", "Network")]
    public async Task A_fully_named_snapshot_survives_transport_encoding_within_the_relays_record_limit()
    {
        source.Sessions = Enumerable.Range(1, 64).Select(NewSession).ToList();
        await using var relay = await TestRelay.StartAsync();
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "publisher", "host");
        var displayName = new string('+', 64);
        Assert.True(await new FleetPublisher(source, host.Id, _ => displayName, time).PublishAsync(host.Relay.RegistryPutAsync));
        var sessions = Assert.Single(await host.Relay.RegistryGetAsync()).GetProperty("record").GetProperty("sessions");
        Assert.Equal(64, sessions.GetArrayLength());
        Assert.All(sessions.EnumerateArray(), s => Assert.Equal(displayName, s.GetProperty("name").GetString()));
    }

    [WindowsFact("FleetList agent credentials use Windows process attribution")]
    public async Task The_real_fleet_list_returns_every_published_session_including_unnamed_ones()
    {
        using var fixture = new Fixture();
        var registry = new SessionRegistry(time);
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Task.CompletedTask;
        }));
        var credentials = new AgentCredentials(fixture.Root, "machine");
        var channel = new Chan();
        var started = time.GetUtcNow();
        var token = credentials.Mint("caller", "launch", 100, started, AgentProtocol.ScopeRead);
        credentials.Accept(channel, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        var list = new FleetList(credentials, new Roster(registry), time, new AgentAuditLog(fixture.Root));
        var result = JsonSerializer.SerializeToElement(await list.HandleAsync(channel, JsonSerializer.SerializeToElement(new { include = "content" })), ProtocolJson.Options);
        Assert.Equal(source.Sessions.Count, result.GetProperty("sessions").GetArrayLength());
        Assert.All(result.GetProperty("sessions").EnumerateArray(), s => Assert.False(s.TryGetProperty("name", out _)));
    }

    sealed class SteppedClock(FakeTimeProvider inner) : TimeProvider
    {
        public TimeSpan Step { get; set; }
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Step;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => inner.CreateTimer(callback, state, dueTime, period);
    }

    static string[] Fields(JsonElement e) => e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();
    internal static Session NewSession(int i) => new()
    {
        Id = i.ToString("x16") + i.ToString("x16"), Agent = AgentKind.Copilot, Status = SessionStatus.Idle,
        StatusSince = Fixture.T0.AddSeconds(i), UpdatedAt = Fixture.T0,
        Title = "private workspace title", Cwd = "private path", Model = "private model",
        Activity = new Activity { Response = "private transcript", UserMessage = "private prompt" },
    };

    internal sealed class Source : ISessionSource
    {
        public List<Session> Sessions = Enumerable.Range(1, 3).Select(NewSession).ToList();
        public Func<string, SessionProcess?> Binding = _ => null;
        public SessionProcess? ProcessOf(string id) => Binding(id);
        // Null, as the interface default, unless a test says which transcripts were read.
        public Func<string, bool>? TranscriptRead;
        public SessionStopSafetySnapshot? CaptureStopSafety() => TranscriptRead is null ? null
            : new(0, Held, [.. Sessions.Select(s => new SessionStopSafety(s, Binding(s.Id), TranscriptRead(s.Id), TranscriptRead(s.Id)))]);
        public DiscoveryHeld? Held { get; set; }
        public readonly HashSet<SessionSubscription> Subscriptions = [];
        public int Snapshots;
        public Action? BeforeSnapshot;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() { BeforeSnapshot?.Invoke(); Snapshots++; return Sessions.ToArray(); }
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? Get(string id) => Sessions.Find(s => s.Id == id);
        // The form before the client budget, where a test needs it to differ from Get's.
        public Func<string, Session?>? Unbudgeted { get; set; }
        public Session? GetUnbudgeted(string id) => Unbudgeted is { } full ? full(id) : Get(id);
        public SessionSubscription Subscribe()
        {
            var subscription = new SessionSubscription(new SubscribeResult(0, Sessions.Count), s => Subscriptions.Remove(s));
            Subscriptions.Add(subscription);
            subscription.Channel.Writer.TryWrite(new(Events.SessionsSynced, new SessionsSynced(0, Held)));
            return subscription;
        }
        public void Notify(string name = Events.SessionUpsert)
        {
            foreach (var subscription in Subscriptions) { subscription.Channel.Writer.TryWrite(new(name, new object())); }
        }
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Roster(SessionRegistry registry) : IFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) =>
            Task.FromResult(RelayFleetRoster.Parse(registry.Read("account").Select(r => JsonSerializer.SerializeToElement(new
            {
                machine = r.Machine, online = r.Fresh,
                record = r.Fresh ? JsonSerializer.Deserialize<JsonElement>(r.Json) : (JsonElement?)null,
            }))));
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
