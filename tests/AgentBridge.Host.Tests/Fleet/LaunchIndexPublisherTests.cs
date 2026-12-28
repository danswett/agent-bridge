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
