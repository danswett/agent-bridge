using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S9 (#5578), O3 as ruled: the target host's session outcome advances its own bound request monotonically, uncertainty is sticky
// history on host custody, only proof of no possible send fails an accepted request, and a late outcome never undoes expiry.
public class RelayMessageOutcomesTests
{
    const string Host = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Sender = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Account = "7";
    readonly MemoryRosterStore store = new();
    readonly FakeTimeProvider clock = new(DateTimeOffset.Parse("2026-12-14T19:00:00Z"));

    RelayMessageQueue Queue(TimeSpan? ttl = null, TimeSpan? retention = null) =>
        new(store, NullLogger<RelayMessageQueue>.Instance, clock, ttl, receiptRetention: retention);

    async Task<RelayMessageQueue.Offer> Accepted(bool ack = true, string session = "session-a")
    {
        var offer = new RelayMessageQueue.Offer(Guid.NewGuid(), Sender, "principal", session, [1, 2, 3]);
        await Queue().AcceptAsync(Account, Host, offer);
        if (ack) { await Queue().AcknowledgeAsync(Account, Host, offer.Request); }
        return offer;
    }

    Task<RelayMessageQueue.Receipt> Report(Guid request, string outcome, string? reason = null, string session = "session-a", RelayMessageQueue? queue = null) =>
        (queue ?? Queue()).OutcomeAsync(Account, Host, request, session, outcome, reason);

    static async Task Refused(string code, Func<Task> act) => Assert.Equal(code, (await Assert.ThrowsAsync<RelayQueueException>(act)).Code);

    async Task<JsonElement> Stored()
    {
        using var document = JsonDocument.Parse((await store.ReadAsync(Assert.Single(store.Names), default))!.Body);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task A_delivered_report_is_terminal_survives_a_restart_and_repeats_idempotently()
    {
        var offer = await Accepted();
        Assert.Equal(("delivered-to-session", false), Shape(await Report(offer.Request, "delivered")));
        Assert.Equal(4, (await Stored()).GetProperty("Version").GetInt32());
        // A lost report is sent again; a reopened queue answers from the stored entry and writes nothing.
        var before = (await store.ReadAsync(Assert.Single(store.Names), default))!.ETag;
        Assert.Equal("delivered-to-session", (await Report(offer.Request, "delivered")).State);
        Assert.Equal("delivered-to-session", (await Report(offer.Request, "uncertain")).State);
        Assert.Equal(before, (await store.ReadAsync(Assert.Single(store.Names), default))!.ETag);
        Assert.Equal("delivered-to-session", (await Queue().LookupAsync(Account, Host, Sender, "principal", offer.Request))!.State);
        await Refused("state-regression", () => Report(offer.Request, "failed", "target-ended"));
    }

    [Fact]
    public async Task Uncertainty_is_sticky_history_a_confirmation_keeps_and_no_failure_can_follow()
    {
        var offer = await Accepted();
        Assert.Equal(("delivered-to-host", true), Shape(await Report(offer.Request, "uncertain")));
        await Refused("state-regression", () => Report(offer.Request, "failed", "target-ended"));
        await Refused("state-regression", () => Report(offer.Request, "failed", "refused"));
        Assert.Equal(("delivered-to-session", true), Shape(await Report(offer.Request, "delivered")));
        Assert.True((await Queue().LookupAsync(Account, Host, Sender, "principal", offer.Request))!.Uncertain);
    }

    [Theory, InlineData("target-ended"), InlineData("refused")]
    public async Task Only_a_proven_no_send_fails_and_a_failure_never_turns_delivered(string reason)
    {
        var offer = await Accepted();
        var failed = await Report(offer.Request, "failed", reason);
        Assert.Equal(("failed", reason), (failed.State, failed.Reason));
        Assert.Equal("failed", (await Report(offer.Request, "failed", reason)).State);
        await Refused("state-regression", () => Report(offer.Request, "delivered"));
        await Refused("state-regression", () => Report(offer.Request, "uncertain"));
        await Refused("state-regression", () => Report(offer.Request, "failed", reason == "refused" ? "target-ended" : "refused"));
    }

    // A lost ack never blocks reporting: a bound outcome on a queued entry takes host custody in the same write, so nothing is reoffered.
    [Theory, InlineData("delivered", "delivered-to-session"), InlineData("uncertain", "delivered-to-host"), InlineData("failed", "failed")]
    public async Task An_outcome_on_a_queued_entry_takes_custody_in_the_same_write(string outcome, string state)
    {
        var offer = await Accepted(ack: false);
        Assert.Equal(state, (await Report(offer.Request, outcome, outcome == "failed" ? "refused" : null)).State);
        Assert.Empty(await Queue().PendingAsync(Account, Host));
        var entry = (await Stored()).GetProperty("Entries")[0];
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("Capsule").ValueKind);
        Assert.Equal(state, (await Queue().AcknowledgeAsync(Account, Host, offer.Request)).State);
    }

    [Fact]
    public async Task Only_the_bound_request_is_advanced()
    {
        var offer = await Accepted();
        await Refused("request-conflict", () => Report(offer.Request, "delivered", session: "session-b"));
        await Refused("not-found", () => Report(Guid.NewGuid(), "delivered"));
        await Refused("not-found", () => Queue().OutcomeAsync("8", Host, offer.Request, "session-a", "delivered", null));
        await Refused("not-found", () => Queue().OutcomeAsync(Account, Sender, offer.Request, "session-a", "delivered", null));
        foreach (var (outcome, reason) in new[] { ("delivered", "refused"), ("failed", null), ("failed", "expired"), ("typed", null) })
        { await Assert.ThrowsAsync<ArgumentException>(() => Report(offer.Request, outcome, reason)); }
        Assert.Equal("delivered-to-host", (await Queue().LookupAsync(Account, Host, Sender, "principal", offer.Request))!.State);
    }

    // Ruled (B): a late authenticated outcome on failed:expired keeps the failure and adds late; late delivered never becomes delivered.
    [Fact]
    public async Task A_late_outcome_on_an_expired_request_keeps_the_failure_and_adds_late()
    {
        var offer = await Accepted(ack: false);
        clock.Advance(TimeSpan.FromMinutes(11));
        var queue = Queue(ttl: TimeSpan.FromMinutes(10));
        Assert.Equal((null, "failed", "expired"), Late(await Report(offer.Request, "failed", "refused", queue: queue)));
        Assert.Equal(("uncertain", "failed", "expired"), Late(await Report(offer.Request, "uncertain", queue: queue)));
        Assert.Equal(("delivered", "failed", "expired"), Late(await Report(offer.Request, "delivered", queue: queue)));
        Assert.Equal(("delivered", "failed", "expired"), Late(await Report(offer.Request, "uncertain", queue: queue)));
        Assert.Equal(("delivered", "failed", "expired"), Late((await queue.LookupAsync(Account, Host, Sender, "principal", offer.Request))!));
    }

    // Retention runs from the latest committed transition; a report for a tombstone is answered expired-retention and changes nothing.
    [Fact]
    public async Task Retention_runs_from_the_latest_transition_and_a_tombstone_answers_expired_retention()
    {
        var offer = await Accepted();
        var retention = TimeSpan.FromMinutes(10);
        clock.Advance(TimeSpan.FromMinutes(6));
        await Report(offer.Request, "uncertain", queue: Queue(retention: retention));
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal("delivered-to-host", (await Queue(retention: retention).LookupAsync(Account, Host, Sender, "principal", offer.Request))!.State);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("expired-retention", (await Report(offer.Request, "delivered", queue: Queue(retention: retention))).State);
        var entry = (await Stored()).GetProperty("Entries")[0];
        Assert.False(entry.TryGetProperty("Uncertain", out _) || entry.TryGetProperty("OutcomeAt", out _));
    }

    // Outcome fields are written only in a version 4 document; earlier versions holding them, or invalid combinations, fail closed.
    [Theory]
    [InlineData(3, "\"delivered-to-host\"", "\"Uncertain\":true,\"OutcomeAt\":\"2026-12-14T19:00:00+00:00\"")]
    [InlineData(4, "\"delivered-to-host\"", "\"Uncertain\":false,\"OutcomeAt\":\"2026-12-14T19:00:00+00:00\"")]
    [InlineData(4, "\"delivered-to-host\"", "\"Uncertain\":true")]
    [InlineData(4, "\"delivered-to-session\"", "\"Late\":\"delivered\",\"OutcomeAt\":\"2026-12-14T19:00:00+00:00\"")]
    [InlineData(4, "\"failed:expired\"", "\"Late\":\"typed\",\"OutcomeAt\":\"2026-12-14T19:00:00+00:00\"")]
    [InlineData(4, "\"failed:refused\"", "\"Uncertain\":true,\"OutcomeAt\":\"2026-12-14T19:00:00+00:00\"")]
    [InlineData(4, "\"failed:target-ended\"", "\"Reason\":null")]
    public async Task Outcome_fields_outside_a_valid_version_4_entry_fail_closed(int version, string state, string fields)
    {
        var offer = await Accepted();
        var name = Assert.Single(store.Names);
        var stored = await store.ReadAsync(name, default);
        var text = Encoding.UTF8.GetString(stored!.Body).Replace("\"Version\":2", $"\"Version\":{version}")
            .Replace("\"delivered-to-host\"", state).Replace(",\"TerminalAt\"", $",{fields},\"TerminalAt\"");
        Assert.NotNull(await store.WriteAsync(name, Encoding.UTF8.GetBytes(text), stored.ETag, default));
        await Refused("unavailable", () => Queue().LookupAsync(Account, Host, Sender, "principal", offer.Request));
    }

    // Each entry reserves only its remaining outcome growth, so on a document filled to its bound every report still commits.
    [Fact]
    public async Task On_a_full_document_every_reserved_outcome_still_commits()
    {
        var ttl = TimeSpan.FromMinutes(10);
        var old = await Accepted(ack: false, session: "session-old");
        clock.Advance(TimeSpan.FromMinutes(5));
        var acked = await Accepted(session: "session-acked");
        var queued = await Accepted(ack: false, session: "session-queued");
        Task Fill(int size) => Queue(ttl).AcceptAsync(Account, Host, new(Guid.NewGuid(), Sender, "principal", "session-fill", new byte[size]));
        while (true)
        {
            try { await Fill(RelayMessageQueue.MaxCapsuleBytes); }
            catch (RelayQueueException e) when (e.Code == "queue-bound") { break; }
        }
        // The last filler is the largest that fits, found by probes whose successful writes are put back: the bound is left tight.
        var name = Assert.Single(store.Names);
        async Task<bool> Fits(int size)
        {
            var before = (await store.ReadAsync(name, default))!;
            try { await Fill(size); }
            catch (RelayQueueException e) when (e.Code == "queue-bound") { return false; }
            Assert.NotNull(await store.WriteAsync(name, before.Body, (await store.ReadAsync(name, default))!.ETag, default));
            return true;
        }
        int low = 0, high = RelayMessageQueue.MaxCapsuleBytes;
        while (low < high) { var mid = (low + high + 1) / 2; if (await Fits(mid)) { low = mid; } else { high = mid - 1; } }
        Assert.True(low > 0);
        await Fill(low);
        clock.Advance(TimeSpan.FromMinutes(6));
        var queue = Queue(ttl);
        Assert.True((await Report(queued.Request, "uncertain", session: "session-queued", queue: queue)).Uncertain);
        Assert.Equal("delivered-to-session", (await Report(queued.Request, "delivered", session: "session-queued", queue: queue)).State);
        Assert.True((await Report(acked.Request, "uncertain", session: "session-acked", queue: queue)).Uncertain);
        Assert.Equal("delivered-to-session", (await Report(acked.Request, "delivered", session: "session-acked", queue: queue)).State);
        Assert.Equal("uncertain", (await Report(old.Request, "uncertain", session: "session-old", queue: queue)).Late);
        Assert.Equal("delivered", (await Report(old.Request, "delivered", session: "session-old", queue: queue)).Late);
        Assert.True((await store.ReadAsync(Assert.Single(store.Names), default))!.Body.Length <= RelayMessageQueue.MaxDocumentBytes);
    }

    // The wire: only the target host's socket reports; results carry uncertain and late, which the typed receipt reads.
    [Fact]
    public async Task The_target_hosts_message_outcome_is_answered_with_uncertain_and_late()
    {
        var offer = await Accepted();
        var host = new Peer(Host);
        var handler = new RelayMessageHandlers(Queue(), host, NullLogger<RelayMessageHandlers>.Instance, clock);
        Task Send(object control) => handler.HandleAsync(JsonSerializer.SerializeToElement(control));
        await Send(new { t = "message-outcome", request = offer.Request, host = Host, session = "session-a", outcome = "uncertain" });
        var reply = host.Replies[^1];
        Assert.True(reply.GetProperty("uncertain").GetBoolean());
        var receipt = RelayMessages.Read(JsonSerializer.SerializeToUtf8Bytes(reply), new(Account, Host, offer.Request, "session-a"));
        Assert.True(Assert.IsType<RelayMessageAtHost>(receipt).Uncertain);

        await Send(new { t = "message-outcome", request = offer.Request, host = Sender, session = "session-a", outcome = "delivered" });
        Assert.Equal("not-target", host.Replies[^1].GetProperty("error").GetString());
        await Send(new { t = "message-outcome", request = offer.Request, host = Host, session = "session-a" });
        Assert.Equal("bad-request", host.Replies[^1].GetProperty("error").GetString());
        await Send(new { t = "message-outcome", request = offer.Request, host = Host, session = "session-a", outcome = "failed", reason = "refused" });
        Assert.Equal("state-regression", host.Replies[^1].GetProperty("error").GetString());
        Assert.Equal("delivered-to-host", (await Queue().LookupAsync(Account, Host, Sender, "principal", offer.Request))!.State);
    }

    [Theory]
    [InlineData("""{"t":"message-result","host":"H","request":"R","state":"failed","reason":"expired","late":"delivered"}""", "delivered", false)]
    [InlineData("""{"t":"message-result","host":"H","request":"R","state":"delivered-to-session","uncertain":true}""", null, true)]
    public void A_receipt_reads_uncertain_and_late(string json, string? late, bool uncertain)
    {
        var request = Guid.NewGuid();
        var receipt = RelayMessages.Read(Encoding.UTF8.GetBytes(json.Replace("\"H\"", $"\"{Host}\"").Replace("\"R\"", $"\"{request:D}\"")), new(Account, Host, request, "s"));
        Assert.Equal((late, uncertain), (receipt.Late, receipt.Uncertain));
    }

    [Theory]
    [InlineData("\"state\":\"queued\",\"uncertain\":true")]
    [InlineData("\"state\":\"delivered-to-host\",\"uncertain\":false")]
    [InlineData("\"state\":\"delivered-to-host\",\"uncertain\":\"true\"")]
    [InlineData("\"state\":\"delivered-to-host\",\"late\":\"delivered\"")]
    [InlineData("\"state\":\"failed\",\"reason\":\"refused\",\"late\":\"delivered\"")]
    [InlineData("\"state\":\"failed\",\"reason\":\"expired\",\"late\":\"typed\"")]
    public void A_receipt_with_uncertain_or_late_out_of_place_is_unreadable(string fields)
    {
        var request = Guid.NewGuid();
        var json = $"{{\"t\":\"message-result\",\"host\":\"{Host}\",\"request\":\"{request:D}\",{fields}}}";
        Assert.Throws<RelayMessageException>(() => RelayMessages.Read(Encoding.UTF8.GetBytes(json), new(Account, Host, request, "s")));
    }

    static (string, bool) Shape(RelayMessageQueue.Receipt receipt) => (receipt.State, receipt.Uncertain);
    static (string?, string, string?) Late(RelayMessageQueue.Receipt receipt) => (receipt.Late, receipt.State, receipt.Reason);

    sealed class Peer(string device) : IRelayMessagePeer
    {
        public readonly List<JsonElement> Replies = [];
        public string Account => RelayMessageOutcomesTests.Account;
        public string Device => device;
        public string Kind => "host";
        public CancellationToken Disconnected => CancellationToken.None;
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(object control, CancellationToken ct) { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }
}
