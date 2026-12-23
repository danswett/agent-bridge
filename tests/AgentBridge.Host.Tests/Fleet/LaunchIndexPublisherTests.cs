using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The launch-request index host side, L2 (roster-launch-request-index.md): a target host puts each remote launch's committed
// status for its own machine, naming the caller device and session; local launches are never published.
public sealed class LaunchIndexPublisherTests
{
    const string Me = "0123456789abcdef0123456789abcdef", Caller = "00112233445566778899aabbccddeeff";
    const string Request = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Local = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", Session = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";

    readonly FakeTimeProvider time = new(DateTimeOffset.UnixEpoch);
    readonly List<JsonElement> sent = [];
    readonly Queue<object> replies = new();
    List<LaunchStatus> rows = [];

    // Puts run two at a time, so the fake relay is locked.
    LaunchIndexPublisher Publisher() => new(() => rows, () => Me, time, null, (message, _) =>
    {
        lock (sent)
        {
            sent.Add(JsonSerializer.SerializeToElement(message(1)));
            return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(replies.Count > 0 ? replies.Dequeue() : new { error = (string?)null }));
        }
    });

    static LaunchStatus Row(string request, string principal, string outcome = "starting", bool registered = false, string? session = null) =>
        new(request, outcome, session, "ask", registered, DateTimeOffset.UnixEpoch) { Principal = principal };

    IEnumerable<JsonElement> Puts => sent.Where(m => m.GetProperty("t").GetString() == "launch-index-put");

    [Fact]
    public async Task A_remote_launch_is_put_for_this_machine_naming_its_caller_once_per_change_and_again_to_reobserve()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/caller-session"), Row(Local, $"agent:{Me}/local"), Row(Session, "person:phone")];

        await publisher.PublishAsync();
        var put = Assert.Single(Puts);
        Assert.Equal((Me, Caller, "caller-session", Request, 1L, "starting"), (put.GetProperty("machine").GetString(), put.GetProperty("callerDevice").GetString(),
            put.GetProperty("principal").GetString(), put.GetProperty("requestId").GetString(), put.GetProperty("revision").GetInt64(), put.GetProperty("outcome").GetString()));
        // The journal's committed outcome time travels with it (review, d0a4d4db).
        Assert.Equal(DateTimeOffset.UnixEpoch, put.GetProperty("changedAt").GetDateTimeOffset());

        await publisher.PublishAsync();
        Assert.Single(Puts);
        rows = [Row(Request, $"agent:{Caller}/caller-session", "started", registered: true, session: Session.ToUpperInvariant())];
        await publisher.PublishAsync();
        var started = Puts.Last();
        // No activation ID in this host's journal yet: registered is never published true.
        Assert.Equal((2L, "started", Session, JsonValueKind.Null), (started.GetProperty("revision").GetInt64(), started.GetProperty("outcome").GetString(),
            started.GetProperty("sessionId").GetString(), started.GetProperty("registered").ValueKind));
        time.Advance(LaunchIndexPublisher.Reobserve);
        await publisher.PublishAsync();
        Assert.Equal(3, Puts.Count());
    }

    [Fact]
    public async Task A_stale_put_resumes_at_the_relays_revision_and_a_row_nobody_opened_is_retried_then_left()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/caller-session")];
        replies.Enqueue(new { error = "stale", revision = 4 });
        await publisher.PublishAsync();
        await publisher.PublishAsync();
        Assert.Equal([1L, 4L], Puts.Select(p => p.GetProperty("revision").GetInt64()));

        rows = [Row(Local, $"agent:{Caller}/caller-session")];
        replies.Enqueue(new { error = "no-row" });
        await publisher.PublishAsync();
        time.Advance(LaunchIndexPublisher.NoRowFor);
        replies.Enqueue(new { error = "no-row" });
        await publisher.PublishAsync();
        await publisher.PublishAsync();
        Assert.Equal(2, Puts.Count(p => p.GetProperty("requestId").GetString() == Local));
    }

    // Registered is published true only with the activation the fleet publisher bound to the launched process: one started no
    // later than the launch reported started. A later process of the same session (a resume) is another execution.
    [Fact]
    public async Task Registration_is_true_only_with_the_launched_processs_activation()
    {
        using var publisher = Publisher();
        const string Bound = "0123456789abcdef0123456789abcdef";
        var processStart = DateTimeOffset.UnixEpoch.AddSeconds(-5);
        publisher.ActivationOf = _ => (Bound, processStart);
        // As the real journal stores it: registered false; the evidence is the fleet publisher's binding.
        rows = [Row(Request, $"agent:{Caller}/caller-session", "started", registered: false, session: Session)];
        await publisher.PublishAsync();
        var put = Puts.Last();
        Assert.Equal((true, Bound), (put.GetProperty("registered").GetBoolean(), put.GetProperty("activationId").GetString()));

        processStart = DateTimeOffset.UnixEpoch.AddSeconds(1);
        time.Advance(LaunchIndexPublisher.Reobserve);
        await publisher.PublishAsync();
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (Puts.Last().GetProperty("registered").ValueKind, Puts.Last().GetProperty("activationId").ValueKind));
        // Not yet started: not registered, whatever the session's binding.
        rows = [Row(Request, $"agent:{Caller}/caller-session", "starting", session: Session)];
        processStart = DateTimeOffset.UnixEpoch.AddSeconds(-5);
        await publisher.PublishAsync();
        Assert.Equal((false, JsonValueKind.Null), (Puts.Last().GetProperty("registered").GetBoolean(), Puts.Last().GetProperty("activationId").ValueKind));
    }

    // L2 review: two callers may use one request ID; each scope keeps its own revision.
    [Fact]
    public async Task Two_callers_with_one_request_id_are_published_apart()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/one")];
        await publisher.PublishAsync();
        rows = [Row(Request, $"agent:{Caller}/one"), Row(Request, $"agent:{Caller}/two")];
        await publisher.PublishAsync();
        rows = [Row(Request, $"agent:{Caller}/two", "failed")];
        await publisher.PublishAsync();
        Assert.Equal([("one", 1L), ("two", 1L), ("two", 2L)], Puts.Select(p => (p.GetProperty("principal").GetString()!, p.GetProperty("revision").GetInt64())));
    }

    // L3: the design's recovery table. Only a fresh, registered, fully bound started row reports an execution; every gap holds.
    [Theory]
    [InlineData(null, null, false, false, "hold", "indexUnavailable")]
    [InlineData("none", null, false, false, "hold", "noRetainedRow")]
    [InlineData("expired", null, false, false, "hold", "expired")]
    [InlineData("ambiguous", null, false, false, "hold", "ambiguous")]
    [InlineData("found", "starting", false, false, "inProgress", null)]
    [InlineData("found", "started", true, false, "started", null)]
    [InlineData("found", "started", false, false, "hold", "unregistered")]
    [InlineData("found", "started", true, true, "hold", "staleObservation")]
    [InlineData("found", "unconfirmed", false, false, "hold", "uncertain")]
    [InlineData("found", "refused", false, false, "refused", null)]
    [InlineData("found", "failed", false, false, "hold", "expired", true)]
    public void A_read_decides_by_the_recovery_table_and_never_relaunches(string? answer, string? outcome, bool registered, bool stale, string decision, string? reason,
        bool pastHorizon = false)
    {
        // Freshness is judged on the relay's store time plus the round trip, never on this host's clock.
        var at = DateTimeOffset.UnixEpoch.AddHours(1);
        var took = TimeSpan.FromSeconds(5);
        object? reply = answer is null ? new { error = "unavailable" } : new
        {
            error = (string?)null, answer, view = new { at },
            request = outcome is null ? null : new
            {
                outcome, sessionId = Session, activationId = registered ? Request : null, registered, expiresAt = at + (pastHorizon ? TimeSpan.FromSeconds(4) : TimeSpan.FromMinutes(10)),
                observations = new[] { new { path = "Q.outcome", expiresAt = at + (stale ? TimeSpan.FromSeconds(4) : TimeSpan.FromSeconds(30)) } },
            },
        };
        var decided = LaunchIndexPublisher.Decide(JsonSerializer.SerializeToElement(reply), took);
        Assert.Equal((decision, reason), (decided.Decision, decided.Reason));
        Assert.Equal(("hold", "unknown"), (LaunchIndexPublisher.Decide(JsonSerializer.SerializeToElement(new { error = (string?)null, answer = "none" }), took).Decision,
            LaunchIndexPublisher.Decide(JsonSerializer.SerializeToElement(new { error = (string?)null, answer = "none" }), took).Reason));
    }

    // Both execution IDs without a verified registration are still not a bound execution.
    [Fact]
    public void Execution_ids_without_registration_hold()
    {
        var at = DateTimeOffset.UnixEpoch;
        var reply = new { error = (string?)null, answer = "found", view = new { at }, request = new { outcome = "started", sessionId = Session, activationId = Request,
            registered = false, expiresAt = at.AddMinutes(10), observations = new[] { new { path = "Q.outcome", expiresAt = at.AddSeconds(30) } } } };
        var decided = LaunchIndexPublisher.Decide(JsonSerializer.SerializeToElement(reply), TimeSpan.Zero);
        Assert.Equal(("hold", "unregistered"), (decided.Decision, decided.Reason));
    }

    // Review (sonnet, dd0ff89b): an open the relay leaves unanswered ends at its own wait without failing; the caller's cancel is
    // the caller's and propagates.
    [Fact]
    public async Task An_unanswered_open_times_out_quietly_but_a_callers_cancel_propagates()
    {
        using var publisher = new LaunchIndexPublisher(() => rows, () => Me, time, null, async (_, token) => { await Task.Delay(Timeout.Infinite, token); return null; });
        await publisher.OpenAsync(Me, Request, "caller-session");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.OpenAsync(Me, Request, "caller-session", cancel.Token));
    }

    [Fact]
    public async Task An_open_that_fails_unexpectedly_is_logged_by_code_and_the_launch_goes_on()
    {
        var logged = new List<string>();
        using var publisher = new LaunchIndexPublisher(() => rows, () => Me, time, logged.Add, (_, _) => throw new InvalidOperationException("secret detail"));
        await publisher.OpenAsync(Me, Request, "caller-session");
        Assert.Equal(["launch index: open failed: InvalidOperationException"], logged);
    }

    [Fact]
    public async Task The_callers_open_names_the_target_request_and_session()
    {
        using var publisher = Publisher();
        await publisher.OpenAsync(Me, Request, "caller-session");
        var open = Assert.Single(sent);
        Assert.Equal(("launch-index-open", Me, Request, "caller-session"), (open.GetProperty("t").GetString(), open.GetProperty("machine").GetString(),
            open.GetProperty("requestId").GetString(), open.GetProperty("principal").GetString()));
    }
}
