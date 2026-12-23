using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Transport;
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

    static LaunchStatus Row(string request, string principal, string outcome = "starting", bool registered = false, string? session = null, string? account = null) =>
        new(request, outcome, session, "ask", registered, DateTimeOffset.UnixEpoch) { Principal = principal, Account = account };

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

    // Review (#7270): a relay conflict on a stale `starting` keeps the launch's later outcome publishable.
    [Fact]
    public async Task A_conflict_does_not_swallow_the_launchs_later_outcome()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/caller-session", "unconfirmed")];
        await publisher.PublishAsync();
        rows = [Row(Request, $"agent:{Caller}/caller-session", "starting")];
        replies.Enqueue(new { error = "conflict" });
        await publisher.PublishAsync();
        await publisher.PublishAsync();
        rows = [Row(Request, $"agent:{Caller}/caller-session", "started")];
        await publisher.PublishAsync();
        Assert.Equal(["unconfirmed", "starting", "started"], Puts.Select(p => p.GetProperty("outcome").GetString()));
    }

    // Review (#7270): a journal row past the relay's launch horizon is expired evidence, never put into a row opened late.
    [Fact]
    public async Task A_row_past_the_launch_horizon_is_not_published()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/caller-session", "failed")];
        time.Advance(LaunchStatusLedger.Retention);
        await publisher.PublishAsync();
        Assert.Empty(Puts);
    }

    // Review (#7270): after a sign-in to another account, what the journal held under the account before is never published.
    [Fact]
    public async Task Facts_from_the_account_before_are_not_published_after_a_sign_in()
    {
        using var publisher = Publisher();
        publisher.Bind("account-a");
        rows = [Row(Request, $"agent:{Caller}/one")];
        await publisher.PublishAsync();
        rows = [Row(Request, $"agent:{Caller}/one", "started"), Row(Request, $"agent:{Caller}/unsent")];
        publisher.Bind("account-b");
        rows = [.. rows, Row(Request, $"agent:{Caller}/two")];
        await publisher.PublishAsync();
        time.Advance(LaunchIndexPublisher.Reobserve);
        await publisher.PublishAsync();
        Assert.Equal(["one", "two", "two"], Puts.Select(p => p.GetProperty("principal").GetString()));
    }

    // Review (#9551): a fact recovered at start is published only under the account the journal recorded it for (#9570); one
    // recorded with no account is never published under whoever signs in.
    [Fact]
    public async Task Facts_recovered_at_start_are_published_only_under_their_recorded_account()
    {
        using var publisher = Publisher();
        rows = [Row(Request, $"agent:{Caller}/legacy"), Row(Request, $"agent:{Caller}/of-a", account: "account-a")];
        publisher.Bind("account-b");
        rows = [.. rows, Row(Request, $"agent:{Caller}/new", account: "account-b")];
        await publisher.PublishAsync();
        publisher.Bind("account-a");
        await publisher.PublishAsync();
        Assert.Equal(["new", "of-a"], Puts.Select(p => p.GetProperty("principal").GetString()));
    }

    // Review (#9551): the journal reads the bound account under its own lock while Bind reads the journal under the publisher's,
    // so the account is read without the publisher's lock.
    [Fact]
    public void The_bound_account_is_read_without_waiting_for_a_bind_in_progress()
    {
        LaunchIndexPublisher? publisher = null;
        var unblocked = 0;
        using var p = publisher = new(() =>
        {
            if (publisher is not null && Task.Run(() => publisher.Account).Wait(TimeSpan.FromSeconds(2))) { unblocked++; }
            return rows;
        }, () => Me, time, null, (_, _) => Task.FromResult<JsonElement?>(null));
        p.Bind("account-a");
        Assert.Equal(1, unblocked);
    }

    // Review (#9551): a connection opened for the account before and attached after a sign-in is not used for the next.
    [Fact]
    public void A_connection_for_another_account_is_not_attached()
    {
        static RelayClient For(string account)
        {
            var c = (RelayClient)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RelayClient));
            typeof(RelayClient).GetProperty(nameof(RelayClient.AccountId))!.SetValue(c, account);
            return c;
        }
        using var publisher = Publisher();
        publisher.Bind("account-a");
        publisher.Bind("account-b");
        publisher.Attach(For("account-a"));
        Assert.Null(publisher.Attached);
        var b = For("account-b");
        publisher.Attach(b);
        Assert.Same(b, publisher.Attached);
    }

    // Review (#9551): puts held behind the two-at-a-time limit are checked again when they go, for the account and the horizon.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_put_held_behind_the_limit_is_dropped_after_a_sign_in_or_past_the_horizon(bool signIn)
    {
        var held = new TaskCompletionSource();
        var puts = 0;
        using var publisher = new LaunchIndexPublisher(() => rows, () => Me, time, null, async (message, _) =>
        {
            if (Interlocked.Increment(ref puts) <= 2) { await held.Task; }
            return JsonSerializer.SerializeToElement(new { error = (string?)null });
        });
        publisher.Bind("account-a");
        rows = [Row(Request, $"agent:{Caller}/one"), Row(Request, $"agent:{Caller}/two"), Row(Request, $"agent:{Caller}/three")];
        var publishing = publisher.PublishAsync();
        for (var i = 0; Volatile.Read(ref puts) < 2 && i < 500; i++) { await Task.Delay(10); }
        if (signIn) { publisher.Bind("account-b"); } else { time.Advance(LaunchStatusLedger.Retention); }
        held.SetResult();
        await publishing;
        Assert.Equal(2, puts);
    }

    // Review (sonnet, dd0ff89b): an open the relay leaves unanswered ends at its own wait without failing; the caller's cancel is
    // the caller's and propagates.
    [Fact]
    public async Task An_unanswered_open_times_out_quietly_but_a_callers_cancel_propagates()
    {
        using var publisher = new LaunchIndexPublisher(() => rows, () => Me, time, null, async (_, token) => { await Task.Delay(Timeout.Infinite, token); return null; });
        await publisher.OpenAsync(Me, Request, "caller-session", null);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publisher.OpenAsync(Me, Request, "caller-session", null, cancel.Token));
    }

    [Fact]
    public async Task An_open_that_fails_unexpectedly_is_logged_by_code_and_the_launch_goes_on()
    {
        var logged = new List<string>();
        using var publisher = new LaunchIndexPublisher(() => rows, () => Me, time, logged.Add, (_, _) => throw new InvalidOperationException("secret detail"));
        await publisher.OpenAsync(Me, Request, "caller-session", null);
        Assert.Equal(["launch index: open failed: InvalidOperationException"], logged);
    }

    [Fact]
    public async Task The_callers_open_names_the_target_request_and_session()
    {
        using var publisher = Publisher();
        await publisher.OpenAsync(Me, Request, "caller-session", null);
        var open = Assert.Single(sent);
        Assert.Equal(("launch-index-open", Me, Request, "caller-session"), (open.GetProperty("t").GetString(), open.GetProperty("machine").GetString(),
            open.GetProperty("requestId").GetString(), open.GetProperty("principal").GetString()));
    }

    // Review (#7270): a launch that waited past a sign-in never sends its target, request or session through the next account's relay.
    [Fact]
    public async Task An_open_for_the_account_before_a_sign_in_sends_nothing()
    {
        using var publisher = Publisher();
        publisher.Bind("account-b");
        await publisher.OpenAsync(Me, Request, "caller-session", "account-a");
        Assert.Empty(sent);
        await publisher.OpenAsync(Me, Request, "caller-session", "account-b");
        Assert.Single(sent);
    }
}
