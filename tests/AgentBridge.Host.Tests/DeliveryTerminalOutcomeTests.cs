using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class DeliveryTerminalOutcomeTests
{
    static readonly DeliverySender Sender = new("sender");
    const string Target = "target", Body = "private message";

    sealed class Fixture : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly List<byte[]> Disk = [];
        public readonly DeliveryJournal Journal;
        public readonly DeliveryLaneScheduler Lane;
        public bool Busy, Revoked, FailWrite, FailAfterSubmit;
        public int Submissions;
        public Fixture(IEnumerable<DeliveryJournalRecord>? records = null)
        {
            Journal = new(new byte[32], bytes =>
            {
                if (FailWrite) { throw new IOException("full"); }
                Disk.Add(bytes);
            }, _ => { }, records, time: Clock);
            Lane = new(Journal, new(Clock), _ => (!Busy, true), (_, _, _) => Task.CompletedTask, _ => { }, Clock)
            {
                Dispatch = (request, _) =>
                {
                    request.HandoffText!();
                    request.KeysGoing?.Invoke();
                    Submissions++;
                    FailWrite |= FailAfterSubmit;
                    return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
                },
            };
        }
        public DeliveryOfferStatus Offer(Guid id) => Lane.Offer(id, Target, Sender, Body, () => true, () => Revoked);
        public DeliveryJournalRecord[] Records => Disk.Select(bytes =>
            JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!).ToArray();
        public DeliveryTerminalOutcome? Read(Guid id) => Journal.Terminal(id, Target, Sender);
        public void Dispose() => Journal.Dispose();
    }

    [Fact]
    public async Task Busy_is_interim_then_delivery_has_one_durable_time_and_reoffers_never_submit_twice()
    {
        using var f = new Fixture { Busy = true };
        var id = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Pending, f.Offer(id).State);
        Assert.Equal(LaneResult.Waiting, await f.Lane.DeliverNextAsync(Target));
        Assert.Null(f.Read(id));
        f.Clock.Advance(TimeSpan.FromMinutes(1)); f.Busy = false;
        Assert.Equal(LaneResult.HandedOff, await f.Lane.DeliverNextAsync(Target));
        var terminal = Assert.IsType<DeliveryTerminalOutcome>(f.Read(id));
        Assert.Equal(("delivered", (string?)null), (terminal.Outcome, terminal.Code));
        Assert.Equal(id.ToString("D"), terminal.Request);
        Assert.Equal(f.Clock.GetUtcNow(), terminal.At);
        var count = f.Disk.Count;
        Assert.Equal(DeliveryOfferState.Delivered, f.Offer(id).State);
        Assert.Equal(LaneResult.Waiting, await f.Lane.DeliverNextAsync(Target));
        Assert.Equal(count, f.Disk.Count);
        Assert.Equal(1, f.Submissions);
        using var restarted = new Fixture(f.Records);
        Assert.Equal(terminal, restarted.Read(id));
        Assert.Equal(DeliveryOfferState.Delivered, restarted.Offer(id).State);
        Assert.Equal(terminal.At, restarted.Lane.Query(id, Target, Sender).At);
        var delivered = f.Journal.Find(id)!;
        Assert.Throws<InvalidOperationException>(() => f.Journal.Write(Target, delivered.Header, Body, DeliveryState.Priority));
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(DeliveryState.Delivered, f.Journal.Write(Target, delivered.Header, Body, DeliveryState.Dropped, reason: "targetEnded"));
        f.Journal.Write(Target, delivered.Header, Body, DeliveryState.Acked);
        Assert.Equal(terminal, f.Read(id));
        Assert.Null(restarted.Journal.Terminal(id, "other", Sender));
        Assert.Null(restarted.Journal.Terminal(id, Target, new("other")));
        Assert.All(f.Disk, bytes => Assert.DoesNotContain(Body, Encoding.UTF8.GetString(bytes)));
    }

    [Theory]
    [InlineData(DeliveryState.Delivered)]
    [InlineData(DeliveryState.Dropped)]
    [InlineData(DeliveryState.Refused)]
    public async Task Submillisecond_terminal_time_is_identical_in_memory_on_disk_and_after_restart(DeliveryState state)
    {
        using var f = new Fixture();
        f.Clock.Advance(TimeSpan.FromTicks(1234567));
        var id = Guid.NewGuid(); f.Offer(id);
        if (state == DeliveryState.Delivered) { await f.Lane.DeliverNextAsync(Target); }
        else { f.Journal.Write(Target, f.Records[0].Header, Body, state, reason: state == DeliveryState.Dropped ? "targetEnded" : "authorityChanged"); }
        var terminal = Assert.IsType<DeliveryTerminalOutcome>(f.Read(id));
        using var restarted = new Fixture(f.Records);
        Assert.Equal(terminal.At, Assert.IsType<DeliveryTerminalOutcome>(restarted.Read(id)).At);
        Assert.Equal(f.Records[^1].RecordedAt, terminal.At);
        Assert.Equal(f.Clock.GetUtcNow().AddTicks(-4567), terminal.At);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Offer(id);
        Assert.Equal(terminal, f.Read(id));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(Body, false)]
    public void Legacy_target_ended_drop_keeps_named_code_only_when_the_body_MAC_is_verifiable(string body, bool verifiable)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid();
        var header = new DeliveryHeader(Sender.From, id.ToString("D"), null, f.Clock.GetUtcNow(), "normal", 0);
        f.Journal.Write(Target, header, body, DeliveryState.Enqueued);
        f.Journal.Write(Target, header, body, DeliveryState.Dropped, reason: "targetEnded");
        using var restarted = new Fixture(f.Records.Select(r => r with { TerminalHmac = null }));
        var status = restarted.Lane.Query(id, Target, Sender);
        Assert.Equal(verifiable ? DeliveryOfferState.Dropped : DeliveryOfferState.Unconfirmed, status.State);
        Assert.Equal(verifiable ? "targetEnded" : null, status.Code);
        Assert.Null(status.At);
        Assert.Null(restarted.Read(id));
    }

    [Theory]
    [InlineData("targetEnded", "targetEnded", null)]
    [InlineData("revoked authority", "refused", "revokedAuthority")]
    public void First_terminal_drop_survives_restart_and_cannot_be_overwritten(string reason, string outcome, string? code)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid(); f.Offer(id);
        var record = Assert.Single(f.Records);
        f.Journal.Write(Target, record.Header, Body, DeliveryState.Dropped, reason: reason);
        var terminal = Assert.IsType<DeliveryTerminalOutcome>(f.Read(id));
        Assert.Equal((outcome, code), (terminal.Outcome, terminal.Code));
        using var restarted = new Fixture(f.Records);
        var count = restarted.Disk.Count;
        restarted.Journal.Write(Target, record.Header, Body, DeliveryState.Dropped, reason: "a different refusal");
        Assert.Equal(count, restarted.Disk.Count);
        Assert.Equal(terminal, restarted.Read(id));
        Assert.Throws<InvalidOperationException>(() => restarted.Journal.ReserveHandoff(Target, record.Header, Body, 'q'));
        Assert.Throws<InvalidOperationException>(() => restarted.Journal.Write("other", record.Header, Body, DeliveryState.Dropped));
        Assert.False(restarted.Journal.RecoverPending(Target, id, Body, out _));
    }

    [Fact]
    public async Task Restart_mid_queue_recovers_then_records_one_outcome()
    {
        using var first = new Fixture { Busy = true };
        var id = Guid.NewGuid(); first.Offer(id);
        using var restarted = new Fixture(first.Records);
        restarted.Lane.Restore([new(id, Target, Target, Sender, Body, "account", new(123, first.Clock.GetUtcNow()), first.Clock.GetUtcNow())],
            _ => (() => true, () => false));
        Assert.Null(restarted.Read(id));
        Assert.Equal(LaneResult.HandedOff, await restarted.Lane.DeliverNextAsync(Target));
        var terminal = Assert.IsType<DeliveryTerminalOutcome>(restarted.Read(id));
        using var again = new Fixture(first.Records.Concat(restarted.Records));
        Assert.Equal(terminal, again.Read(id));
        Assert.Equal(DeliveryOfferState.Delivered, again.Offer(id).State);
    }

    [Fact]
    public async Task Revoked_authority_is_a_named_durable_refusal()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid(); f.Offer(id); f.Revoked = true;
        await f.Lane.DeliverNextAsync(Target);
        Assert.Equal("revokedAuthority", Assert.IsType<DeliveryTerminalOutcome>(f.Read(id)).Code);
        using var restarted = new Fixture(f.Records);
        Assert.Equal(f.Read(id), restarted.Read(id));
    }

    [Theory]
    [InlineData(false, "authorityChanged")]
    [InlineData(true, "revokedAuthority")]
    public void Admission_refusals_are_durable_and_cannot_be_reoffered(bool revoked, string code)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid();
        Assert.Equal(code, f.Lane.Offer(id, Target, Sender, Body, () => false, () => revoked).Code);
        var terminal = Assert.IsType<DeliveryTerminalOutcome>(f.Read(id));
        Assert.Equal(("refused", code, f.Clock.GetUtcNow()), (terminal.Outcome, terminal.Code, terminal.At));
        using var restarted = new Fixture(f.Records);
        Assert.Equal(terminal, restarted.Read(id));
        Assert.Equal(DeliveryOfferState.Refused, restarted.Offer(id).State);
        Assert.Empty(restarted.Disk);
        using var failed = new Fixture { FailWrite = true };
        Assert.Throws<IOException>(() => failed.Lane.Offer(id, Target, Sender, Body, () => false, () => revoked));
        Assert.Null(failed.Read(id));
        Assert.True(failed.Journal.Uncertain);
    }

    [Fact]
    public async Task Failed_post_submit_append_stays_uncertain_and_never_resubmits_after_restart()
    {
        using var f = new Fixture { FailAfterSubmit = true };
        var id = Guid.NewGuid(); f.Offer(id);
        Assert.Equal(LaneResult.Unconfirmed, await f.Lane.DeliverNextAsync(Target));
        Assert.Null(f.Read(id));
        using var restarted = new Fixture(f.Records);
        Assert.Null(restarted.Read(id));
        Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Offer(id).State);
        Assert.Throws<InvalidOperationException>(() => restarted.Journal.Write(Target, restarted.Journal.Find(id)!.Header,
            Body, DeliveryState.Dropped, reason: "targetEnded"));
        Assert.Equal(LaneResult.Waiting, await restarted.Lane.DeliverNextAsync(Target));
        Assert.Equal(0, restarted.Submissions);
    }

    [Fact]
    public void Conflicting_authenticated_replay_cannot_replace_the_first_terminal_or_restore_its_queue()
    {
        var id = Guid.NewGuid();
        using var first = new Fixture(); first.Offer(id);
        using var conflicting = new Fixture(); conflicting.Offer(id);
        first.Journal.Write(Target, first.Records[0].Header, Body, DeliveryState.Dropped, reason: "targetEnded");
        conflicting.Journal.Write(Target, conflicting.Records[0].Header, Body, DeliveryState.Dropped, reason: "revoked authority");
        using var restarted = new Fixture(first.Records.Concat(conflicting.Records).Append(first.Records[0]));
        Assert.Equal(first.Read(id), restarted.Read(id));
        Assert.Empty(restarted.Journal.PendingRecords());
        Assert.Equal("targetEnded", restarted.Offer(id).Code);
        Assert.Empty(restarted.Disk);
    }

    [Theory]
    [InlineData("time")]
    [InlineData("sender")]
    [InlineData("target")]
    [InlineData("outcome")]
    [InlineData("mac")]
    public async Task Failed_terminal_append_never_claims_an_outcome_and_tampered_metadata_is_refused(string field)
    {
        using var f = new Fixture();
        var id = Guid.NewGuid(); f.Offer(id);
        var record = Assert.Single(f.Records);
        f.FailWrite = true;
        Assert.Throws<IOException>(() => f.Journal.Write(Target, record.Header, Body, DeliveryState.Dropped, reason: "targetEnded"));
        Assert.Null(f.Read(id));
        using var healthy = new Fixture();
        healthy.Offer(Guid.NewGuid());
        await healthy.Lane.DeliverNextAsync(Target);
        var records = healthy.Records;
        var terminal = records[^1];
        records[^1] = field switch
        {
            "time" => terminal with { RecordedAt = terminal.RecordedAt.AddHours(1) },
            "sender" => terminal with { Header = terminal.Header with { From = "agent:other" } },
            "target" => terminal with { Session = "other" },
            "outcome" => terminal with { State = "dropped", Reason = "targetEnded" },
            _ => terminal with { TerminalHmac = "invalid" },
        };
        Assert.Throws<InvalidDataException>(() => new Fixture(records));
    }
}
