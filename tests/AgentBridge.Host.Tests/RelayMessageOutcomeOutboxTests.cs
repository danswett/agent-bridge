using AgentBridge.Host;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

// S9b (#5578, O3 items 4-5): the target host reports each acknowledged relay message's session outcome from its durable journal,
// keeps every request it owes a report across a restart, resends a lost one, and never re-types to obtain one.
public sealed class RelayMessageOutcomeOutboxTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-relay-outcomes-" + Guid.NewGuid().ToString("N"));
    readonly List<(Guid Request, string Session, string Outcome, string? Reason)> reports = [];
    DeliveryOfferStatus? status = new(DeliveryOfferState.Queued);
    bool targetEnded;
    Func<string, (string?, string?)> answer = outcome => (outcome == "uncertain" ? "delivered-to-host" : outcome == "delivered" ? "delivered-to-session" : "failed", null);

    RelayMessageOutcomeOutbox Outbox() { Directory.CreateDirectory(folder); return new(folder, _ => { }); }

    Task<int> Tick(RelayMessageOutcomeOutbox outbox) => outbox.TickAsync((_, _, _) => status, (request, session, outcome, reason, _) =>
    {
        reports.Add((request, session, outcome, reason));
        return Task.FromResult(answer(outcome));
    }, CancellationToken.None, _ => targetEnded);

    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); } }

    // The journal refuses a drop or refusal after any handoff, so only those prove no possible send; unproven typing is uncertain.
    [Theory]
    [InlineData("Delivered", null, "delivered", null)]
    [InlineData("Unconfirmed", null, "uncertain", null)]
    [InlineData("Dropped", "targetEnded", "failed", "target-ended")]
    [InlineData("Dropped", "pendingPayloadUnavailable", "failed", "refused")]
    [InlineData("Refused", "laneStopped", "failed", "refused")]
    [InlineData("Refused", "unknownRequest", "uncertain", null)]
    [InlineData("Refused", "requestReused", "uncertain", null)]
    [InlineData("Refused", "mailbox-damaged", "uncertain", null)]
    [InlineData("Queued", null, null, null)]
    [InlineData("Pending", null, null, null)]
    public void The_journal_outcome_maps_to_the_report(string state, string? code, string? outcome, string? reason) =>
        Assert.Equal(outcome is null ? null : (outcome, reason), RelayMessageOutcomeOutbox.Map(new(Enum.Parse<DeliveryOfferState>(state), Code: code)));

    // A mailbox page can be read before its commit and the read is not journaled, so a mailbox drop never proves no delivery.
    [Theory, InlineData("Dropped", "targetEnded"), InlineData("Dropped", null), InlineData("Refused", "laneStopped")]
    public void A_mailbox_drop_is_uncertain_never_failed(string state, string? code) =>
        Assert.Equal(("uncertain", (string?)null), RelayMessageOutcomeOutbox.Map(new(Enum.Parse<DeliveryOfferState>(state), Code: code) { Mailbox = true }));

    [WindowsFact("The outcome outbox folder is private on Windows.")]
    public async Task Queued_reports_nothing_uncertain_is_kept_and_delivered_is_reported_once()
    {
        var outbox = Outbox(); var request = Guid.NewGuid();
        outbox.Track(request, "s", "agent:h/s");
        Assert.Equal(0, await Tick(outbox));
        status = new(DeliveryOfferState.Unconfirmed);
        Assert.Equal(1, await Tick(outbox));
        Assert.Equal(0, await Tick(outbox));
        status = new(DeliveryOfferState.Delivered);
        Assert.Equal(1, await Tick(outbox));
        Assert.Equal(0, await Tick(outbox));
        Assert.Equal([(request, "s", "uncertain", (string?)null), (request, "s", "delivered", null)], reports);
        Assert.Empty(Directory.GetFiles(Path.Combine(folder, "relay-message-outcomes"), "*.json"));
    }

    // Tracking is written before any report, so a report lost to a failed connection or a restart is sent again.
    [WindowsFact("The outcome outbox folder is private on Windows.")]
    public async Task A_lost_report_is_sent_again_after_a_restart()
    {
        var request = Guid.NewGuid();
        Outbox().Track(request, "s", "agent:h/s");
        status = new(DeliveryOfferState.Dropped, Code: "targetEnded");
        answer = _ => throw new IOException("socket lost");
        Assert.Equal(0, await Tick(Outbox()));
        answer = _ => (null, "unavailable");
        await Tick(Outbox());
        answer = _ => ("failed", null);
        await Tick(Outbox());
        Assert.Equal(0, await Tick(Outbox()));
        Assert.Equal(3, reports.Count);
        Assert.All(reports, r => Assert.Equal((request, "failed", "target-ended"), (r.Request, r.Outcome, r.Reason)));
    }

    // A refusal that no retry can change ends the report; a failure is never sent once uncertainty was reported.
    [WindowsTheory("The outcome outbox folder is private on Windows.")]
    [InlineData("state-regression")]
    [InlineData("not-found")]
    [InlineData("request-conflict")]
    public async Task A_final_refusal_stops_reporting(string error)
    {
        var outbox = Outbox();
        outbox.Track(Guid.NewGuid(), "s", "agent:h/s");
        status = new(DeliveryOfferState.Delivered);
        answer = _ => (null, error);
        await Tick(outbox);
        await Tick(outbox);
        Assert.Single(reports);
    }

    [WindowsFact("The outcome outbox folder is private on Windows.")]
    public async Task No_failure_follows_a_reported_uncertainty()
    {
        var outbox = Outbox();
        outbox.Track(Guid.NewGuid(), "s", "agent:h/s");
        status = new(DeliveryOfferState.Unconfirmed);
        await Tick(outbox);
        status = new(DeliveryOfferState.Dropped, Code: "targetEnded");
        await Tick(outbox);
        await Tick(outbox);
        Assert.Equal(["uncertain"], reports.Select(r => r.Outcome));
    }

    // S13: a delivery the lane never took, for an ended target, is reported failed target-ended only while the lane still has no record
    // of it and the evidence holds; a lane that takes it reports its own outcome, and a target back again owes nothing.
    [WindowsTheory("The outcome outbox folder is private on Windows.")]
    [InlineData("ended", "failed target-ended")]
    [InlineData("not-ended", "")]
    [InlineData("taken", "delivered")]
    public async Task An_ended_target_is_reported_failed_only_while_nothing_was_sent(string how, string expected)
    {
        var outbox = Outbox();
        outbox.TrackEnded(Guid.NewGuid(), "s", "agent:h/s");
        status = new(DeliveryOfferState.Refused, Code: "unknownRequest");
        targetEnded = how == "ended";
        if (how == "taken") { status = new(DeliveryOfferState.Queued); await Tick(outbox); status = new(DeliveryOfferState.Delivered); }
        await Tick(outbox);
        await Tick(outbox);
        Assert.Equal(expected, string.Join(",", reports.Select(r => $"{r.Outcome} {r.Reason}".Trim())));
        Assert.Equal(how == "ended", Directory.GetFiles(Path.Combine(folder, "relay-message-outcomes"), "*.json").Length == 1);
    }

    // Once a failure was sent it stays the request's fence: a lost answer is followed by the same failure whatever the evidence says
    // later, and a committed one leaves a tombstone, so a stale reoffer of a returning session is never handed to the lane.
    [WindowsFact("The outcome outbox folder is private on Windows.")]
    public async Task A_sent_failure_stays_the_requests_fence()
    {
        var outbox = Outbox(); var request = Guid.NewGuid();
        outbox.TrackEnded(request, "s", "agent:h/s");
        status = new(DeliveryOfferState.Refused, Code: "unknownRequest");
        targetEnded = true;
        answer = _ => throw new IOException("answer lost");
        await Tick(outbox);
        targetEnded = false;
        answer = _ => ("failed", null);
        await Tick(outbox);
        await Tick(outbox);
        Assert.Equal(["failed", "failed"], reports.Select(r => r.Outcome));
        Assert.True(outbox.OwesEnded(request));
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string reason) { if (!OperatingSystem.IsWindows()) { Skip = reason; } }
    }
}
