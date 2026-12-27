using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6398 Decision 3: under rosterDurableErrorV1 each row carries its activation, durable-v1 support and its durable error,
// an explicit null until a structured error is observed, kept across a host restart and cleared only by a recovery observation.
public sealed class FleetDurableErrorTests : IDisposable
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];
    readonly string folder = Directory.CreateTempSubdirectory("durable-errors-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    JsonElement Row => sent[^1].GetProperty("sessions")[0];

    FleetPublisher Publisher() => new(source, "machine", time: time,
        activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time));

    Task<bool> Publish(FleetPublisher publisher) => publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true,
        relaySupportsLaneErrors: true, relaySupportsDurableErrors: true);

    [Fact]
    public async Task A_row_publishes_no_error_known_then_its_durable_error_across_restart_until_recovery()
    {
        var started = time.GetUtcNow().AddMinutes(-5);
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, started);
        source.TranscriptRead = _ => true;
        var publisher = Publisher();
        Assert.True(await Publish(publisher));
        var activation = Row.GetProperty("activationId").GetString();
        Assert.Matches("^[0-9a-f]{32}$", activation);
        Assert.Equal("durable-v1", Row.GetProperty("errorSupport").GetString());
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);

        var failedAt = time.GetUtcNow().AddSeconds(-30);
        source.Sessions[0] = source.Sessions[0] with { Attention = new Attention { Kind = AttentionKind.Error, ErrorClass = ErrorClass.Rate, Since = failedAt } };
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await Publish(publisher));
        var error = Row.GetProperty("error");
        Assert.Equal(["error", "rate", "rate"], new[] { "kind", "category", "code" }.Select(k => error.GetProperty(k).GetString()));
        Assert.Equal(failedAt, error.GetProperty("since").GetDateTimeOffset());

        // A host restart with the same live process keeps the activation and its error; since is not reset.
        time.Advance(TimeSpan.FromSeconds(1));
        var restarted = Publisher();
        Assert.True(await Publish(restarted));
        Assert.Equal(activation, Row.GetProperty("activationId").GetString());
        Assert.Equal(error.GetRawText(), Row.GetProperty("error").GetRawText());

        // Attention that merely disappears (a retry prompt) is not recovery: the recorded error stands.
        source.Sessions[0] = source.Sessions[0] with { Attention = null };
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await Publish(restarted));
        Assert.Equal(error.GetRawText(), Row.GetProperty("error").GetRawText());

        // A new process is a new activation that inherits nothing: the transcript's older attention is neither its error nor
        // an observation that it has none, so it is unknown until the attention clears.
        source.Sessions[0] = source.Sessions[0] with { Attention = new Attention { Kind = AttentionKind.SignInNeeded, Since = failedAt } };
        source.Binding = _ => new SessionProcess(11, time.GetUtcNow());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await Publish(restarted));
        Assert.NotEqual(activation, Row.GetProperty("activationId").GetString());
        Assert.Equal("unknown", Row.GetProperty("errorSupport").GetString());
        Assert.False(Row.TryGetProperty("error", out _));
        source.Sessions[0] = source.Sessions[0] with { Attention = null };
        Assert.True(await Publish(restarted));
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task A_row_without_a_bindable_execution_never_claims_durable_support()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => null;
        var publisher = Publisher();
        Assert.True(await Publish(publisher));
        Assert.False(Row.TryGetProperty("activationId", out _));
        Assert.False(Row.TryGetProperty("errorSupport", out _));
        source.Binding = _ => new SessionProcess(10, null);
        Assert.True(await Publish(publisher));
        Assert.Equal("unknown", Row.GetProperty("errorSupport").GetString());
        Assert.False(Row.TryGetProperty("error", out _));
        // An unread transcript is no observation that there is no error.
        source.Binding = _ => new SessionProcess(12, time.GetUtcNow());
        source.TranscriptRead = _ => false;
        Assert.True(await Publish(publisher));
        Assert.Equal("unknown", Row.GetProperty("errorSupport").GetString());
        source.TranscriptRead = _ => true;
        Assert.True(await Publish(publisher));
        Assert.Equal("durable-v1", Row.GetProperty("errorSupport").GetString());
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);
    }

    // Eng ruling A (#6398): the model seen answering strictly after the error began clears it once, in the same activation; an
    // answer at or before it, or none, keeps it; attention it answered past is not recorded again; a later error starts afresh.
    [Fact]
    public async Task Only_a_model_answer_after_the_error_recovers_it()
    {
        var started = time.GetUtcNow().AddMinutes(-5);
        var failedAt = time.GetUtcNow().AddSeconds(-30);
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Attention = new Attention { Kind = AttentionKind.Error, ErrorClass = ErrorClass.Model, Since = failedAt } }];
        source.Binding = _ => new SessionProcess(10, started);
        var publisher = Publisher();
        Assert.True(await Publish(publisher));
        var error = Row.GetProperty("error").GetRawText();
        Assert.Equal("model", Row.GetProperty("error").GetProperty("code").GetString());

        source.Sessions[0] = source.Sessions[0] with { AnsweredAt = failedAt };
        Assert.True(await Publish(publisher));
        Assert.Equal(error, Row.GetProperty("error").GetRawText());

        source.Sessions[0] = source.Sessions[0] with { AnsweredAt = failedAt.AddSeconds(1) };
        Assert.True(await Publish(publisher));
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);
        Assert.True(await Publish(publisher));
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);

        var again = time.GetUtcNow().AddSeconds(-5);
        source.Sessions[0] = source.Sessions[0] with { Attention = new Attention { Kind = AttentionKind.Error, ErrorClass = ErrorClass.Model, Since = again } };
        Assert.True(await Publish(publisher));
        Assert.Equal(again, Row.GetProperty("error").GetProperty("since").GetDateTimeOffset());
    }

    // #8927: a restarted Linux host re-estimates the same process's start up to a second off, across a whole second here.
    [Fact]
    public async Task A_restart_that_re_estimates_the_start_across_a_second_keeps_the_activation_and_its_published_start()
    {
        var started = new DateTimeOffset(2026, 12, 12, 8, 55, 0, 900, TimeSpan.Zero);
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, started);
        Assert.True(await Publish(Publisher()));
        var activation = Row.GetProperty("activationId").GetString();
        Assert.Equal("2026-12-12T08:55:00Z", Row.GetProperty("startedAt").GetString());

        source.Binding = _ => new SessionProcess(10, started.AddMilliseconds(400));
        Assert.True(await Publish(Publisher()));
        Assert.Equal(activation, Row.GetProperty("activationId").GetString());
        Assert.Equal("2026-12-12T08:55:00Z", Row.GetProperty("startedAt").GetString());

        source.Binding = _ => new SessionProcess(10, started.AddSeconds(2));
        Assert.True(await Publish(Publisher()));
        Assert.NotEqual(activation, Row.GetProperty("activationId").GetString());
        Assert.Equal("2026-12-12T08:55:02Z", Row.GetProperty("startedAt").GetString());
    }

    // #9672: claim/release look up the current activation with the same StartSlack as Get, so a restart's re-estimate keeps it.
    [Fact]
    public void Current_finds_the_activation_across_a_re_estimated_start_within_the_slack_only()
    {
        var started = new DateTimeOffset(2026, 12, 12, 8, 55, 0, 900, TimeSpan.Zero);
        var activation = new FleetActivations(folder, time).Get("s1", new SessionProcess(10, started));
        var restarted = new FleetActivations(folder, time);
        Assert.Equal(activation, restarted.Current("s1", new SessionProcess(10, started.AddMilliseconds(400))));
        Assert.Null(restarted.Current("s1", new SessionProcess(10, started.AddSeconds(2))));
        Assert.Null(restarted.Current("s1", new SessionProcess(11, started)));
    }

    // #6398 store generation: a lost error file must not let an activation minted before it publish a fresh no-error-known,
    // since its record may be what was lost; a new process binds to the new generation and reads as usual.
    [Fact]
    public async Task A_lost_error_store_never_clears_an_activation_minted_before_it()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, time.GetUtcNow().AddMinutes(-5));
        source.TranscriptRead = _ => true;
        Assert.True(await Publish(Publisher()));
        var activation = Row.GetProperty("activationId").GetString();
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);

        File.Delete(Path.Combine(folder, DurableSessionErrors.FileName));
        var restarted = Publisher();
        Assert.True(await Publish(restarted));
        Assert.Equal(activation, Row.GetProperty("activationId").GetString());
        Assert.Equal("unknown", Row.GetProperty("errorSupport").GetString());

        source.Binding = _ => new SessionProcess(11, time.GetUtcNow());
        Assert.True(await Publish(restarted));
        Assert.Equal("durable-v1", Row.GetProperty("errorSupport").GetString());
        Assert.Equal(JsonValueKind.Null, Row.GetProperty("error").ValueKind);
    }

    [Fact]
    public void Production_publishes_durable_errors_only_with_the_relay_capability()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var publication = program[program.IndexOf("fleetPublication.RunAsync(", StringComparison.Ordinal)..];
        Assert.Contains("relaySupportsDurableErrors: relay.Capabilities.Contains(RosterDurableError.RelayCapability),", publication);
        Assert.Contains("relaySupportsFieldObservedAtV2: relay.Capabilities.Contains(RosterFieldObservedAt.WidenedCapability),", publication);
    }

    // Eng flip conditions (#6398): a reader (any since #6092) still lists a row carrying durable members, with no lane error
    // invented from it; an old host's row (no capability) still reads; and without the capability the old path is unchanged.
    [Fact]
    public async Task Old_readers_old_hosts_and_a_missing_capability_keep_working()
    {
        var started = time.GetUtcNow().AddMinutes(-5);
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Attention = new Attention { Kind = AttentionKind.Error, ErrorClass = ErrorClass.Rate, Since = time.GetUtcNow().AddSeconds(-10) } }];
        source.Binding = _ => new SessionProcess(10, started);
        JsonElement Frame() => JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = sent[^1] });

        Assert.True(await Publish(Publisher()));
        Assert.Equal("durable-v1", Row.GetProperty("errorSupport").GetString());
        var listed = Assert.Single(Assert.Single(RelayFleetRoster.Parse([Frame()])).Sessions);
        Assert.False(listed.Evidence?.Copy().ContainsKey("error") ?? false);

        // An old host: no capability, so no durable member, and the lane-error path is as before.
        source.Sessions[0] = source.Sessions[0] with { Attention = null, QueueDeferral = new("lane-parked", started, started, 0, false) { LaneError = "composer-unverified" } };
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true));
        Assert.False(Row.TryGetProperty("errorSupport", out _));
        Assert.Equal("lane-parked", Row.GetProperty("error").GetProperty("code").GetString());
        Assert.Single(Assert.Single(RelayFleetRoster.Parse([Frame()])).Sessions);
    }

    [Fact]
    public async Task Without_the_capability_or_the_stores_no_durable_member_is_published()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, time.GetUtcNow());
        Assert.True(await Publisher().PublishAsync(Put, relaySupportsEvidence: true, relaySupportsLaneErrors: true));
        Assert.False(Row.TryGetProperty("activationId", out _));
        Assert.False(Row.TryGetProperty("errorSupport", out _));
        // Wired but dark, the stores write nothing (Program.cs constructs them on every host).
        Assert.Empty(Directory.GetFiles(folder));
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsDurableErrors: true));
        Assert.False(Row.TryGetProperty("errorSupport", out _));
    }
}
