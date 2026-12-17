using AgentBridge.Host.Delivery.Control;
using Xunit;

public sealed class TurnControlDurabilityTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task An_effect_without_a_durable_outcome_returns_uncertain_and_is_not_reissued(bool cancel, bool denied)
    {
        var ledger = new TurnLedger("epoch");
        var runtime = new Runtime(ledger);
        var journal = new Journal(denied);
        var id = Guid.NewGuid();
        if (cancel) { ledger.TurnStarted("A"); }
        Task<ControlOutcome> Run(TurnControl controller) => cancel
            ? controller.CancelTurnAsync(id, new("epoch", "A", 0))
            : controller.SendNextTurnAsync(id, "epoch", 0, "next");

        var outcome = await Run(new(runtime, ledger, journal));

        Assert.Equal(ControlOutcomeKind.Uncertain, outcome.Kind);
        Assert.True(outcome.ExactFence);
        Assert.Equal(cancel ? "A" : "sent", outcome.AffectedTurnId);
        Assert.Equal(cancel ? "tool still running" : null, outcome.RemainingWork);
        Assert.Equal(1, runtime.Calls);
        Assert.Null(journal.Record!.Outcome);

        ledger.OwnerSubmitted();
        ledger.TurnStarted("B");
        var restarted = new Runtime(ledger);
        Assert.Equal(ControlOutcomeKind.Uncertain, (await Run(new(restarted, ledger, journal))).Kind);
        Assert.Equal(0, restarted.Calls);
        Assert.Equal("B", ledger.Snapshot().ActiveTurnId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refusal_without_a_durable_outcome_remains_uncertain_after_a_capability_upgrade(bool cancel)
    {
        var ledger = new TurnLedger("epoch");
        var runtime = new Runtime(ledger, fences: false);
        var journal = new Journal(denied: false);
        var id = Guid.NewGuid();
        if (cancel) { ledger.TurnStarted("A"); }
        Task<ControlOutcome> Run(TurnControl controller) => cancel
            ? controller.CancelTurnAsync(id, new("epoch", "A", 0))
            : controller.SendNextTurnAsync(id, "epoch", 0, "next");

        Assert.Equal(ControlOutcomeKind.Uncertain, (await Run(new(runtime, ledger, journal))).Kind);
        Assert.Equal(0, runtime.Calls);
        var upgraded = new Runtime(ledger);
        Assert.Equal(ControlOutcomeKind.Uncertain, (await Run(new(upgraded, ledger, journal))).Kind);
        Assert.Equal(0, upgraded.Calls);
    }

    sealed class Journal(bool denied) : IControlJournal
    {
        public ControlRecord? Record;
        public bool TryClaim(ControlRequest request)
        {
            if (Record is not null) { return false; }
            Record = new(request, null);
            return true;
        }
        public ControlRecord? Find(Guid controlId) => Record?.Request.ControlId == controlId ? Record : null;
        public void Save(ControlRecord record)
        {
            if (denied) { throw new UnauthorizedAccessException("fake outcome write denied"); }
            throw new IOException("fake outcome write failed");
        }
    }

    sealed class Runtime(TurnLedger ledger, bool fences = true) : ITurnRuntime
    {
        public int Calls;
        public bool FencesAtEffect => fences;
        public Task<RuntimeEffect> CancelAsync(TurnFence expected, CancellationToken cancellationToken)
        {
            Calls++;
            ledger.TurnEnded(expected.TurnId);
            return Task.FromResult(new RuntimeEffect(EffectResult.Applied, expected.TurnId, "tool still running"));
        }
        public Task<RuntimeEffect> SendNextTurnAsync(string runtimeEpoch, long ownerRevision, string text, CancellationToken cancellationToken)
        {
            Calls++;
            ledger.TurnStarted("sent");
            return Task.FromResult(new RuntimeEffect(EffectResult.Applied, "sent"));
        }
    }
}
