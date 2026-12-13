using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The isolated committer's core (no-restart-update-architecture.md section 5 step 2).
public sealed partial class SlotPreparationTests
{
    const string CommitTxn = "fedcba9876543210fedcba9876543210";
    readonly FakeTimeProvider commitTime = new(DateTimeOffset.UtcNow);

    UpdateCommitter.Request Admitted(SlotPointer.Target next, long generation, long? oldGeneration, bool handoff = true)
    {
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            var identity = new UpdateObserver.Identity(self.Id, self.StartTime.ToUniversalTime().Ticks);
            new UpdateObserver(Root).Ready(identity, identity);
        }
        var intents = new WriterIntent(Root, commitTime);
        using (var held = intents.Lock(TimeSpan.FromSeconds(5))!)
        {
            var intent = intents.Register(held, 10, 20, CommitTxn, generation, () => null);
            // A generation that is not newer cannot even be handed off; the committer refuses it first.
            if (handoff) { new BaselineHandoff(Root, commitTime).Persist(held, intent, 10, 20, HandoffPair); }
        }
        return new(10, 20, CommitTxn, generation, oldGeneration, next);
    }

    UpdateTransaction.Record? Transaction => new UpdateTransaction(Root, commitTime).Read();
    static readonly UpdateObserver.Identity Acknowledger = new(41, 410);
    static readonly UpdateTransaction.Pair HandoffPair = new(100, 200, 101, 201);
    string HandoffFile => Path.Combine(Root, "baseline-handoff.json");
    static bool Running(int pid, long started) => new UpdateObserver.Identity(pid, started) == Acknowledger;

    [Fact]
    public void The_committer_publishes_the_record_then_the_pointer_at_the_transactions_generation()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        UpdateTransaction.Record? seen = null;

        var refusal = new UpdateCommitter(Root, commitTime).Commit(Admitted(next, 7, 1), record =>
        {
            seen = record;
            // Acknowledged while the record is durable and the old pointer still stands.
            Assert.Equal(record, Transaction);
            Assert.Equal(1, new SlotPointer(Root).Generation());
            return Acknowledger;
        }, Running);

        Assert.Null(refusal);
        var committed = Transaction!;
        Assert.Equal(seen, committed);
        Assert.Equal((UpdateTransaction.Phase.PendingHealth, 7L, old, next, HandoffPair),
            (committed.Phase, committed.Generation, committed.Previous, committed.Next, committed.OldPair));
        using var active = new SlotPointer(Root).Read()!;
        Assert.Equal((next, (long?)7), (active.Target, active.Generation));
    }

    [Fact]
    public void A_first_commit_records_legacy_as_the_previous_target()
    {
        var next = PointerTarget("new");
        Assert.Null(new UpdateCommitter(Root, commitTime).Commit(Admitted(next, 1, null), _ => Acknowledger, Running));
        Assert.Null(Transaction!.Previous);
        Assert.Equal(1, new SlotPointer(Root).Generation());
    }

    [Theory]
    [InlineData("unacknowledged", "observer-not-acknowledged")]
    [InlineData("deadline", "update-deadline-passed")]
    [InlineData("slow-acknowledgment", "writer-deadline-passed")]
    [InlineData("observer-died", "observer-gone")]
    [InlineData("broken-slot", "pointer-publication-failed")]
    public void Without_the_commit_point_the_record_is_aborting_and_the_old_pointer_stands(string failure, string refusal)
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var request = Admitted(next, 7, 1);
        if (failure == "broken-slot") { File.WriteAllText(Path.Combine(Root, next.Slot.RelativePath, "AgentBridge.exe"), "tampered"); }

        var why = new UpdateCommitter(Root, commitTime).Commit(request, _ =>
        {
            if (failure == "deadline") { commitTime.Advance(WriterIntent.UpdateBudget); }
            if (failure == "slow-acknowledgment") { commitTime.Advance(WriterIntent.WriterBudget); }
            return failure == "unacknowledged" ? null : failure == "observer-died" ? new(42, 420) : Acknowledger;
        }, Running);

        Assert.Equal(refusal, why);
        Assert.Equal(UpdateTransaction.Phase.Aborting, Transaction!.Phase);
        using var active = new SlotPointer(Root).Read()!;
        Assert.Equal((old, (long?)1), (active.Target, active.Generation));
    }

    [Theory]
    [InlineData("other-helper", "writer-intent-mismatch")]
    [InlineData("writer-deadline", "writer-deadline-passed")]
    [InlineData("pointer-moved", "pointer-changed")]
    [InlineData("old-generation", "generation-not-newer")]
    [InlineData("not-ready", "watchdog-not-ready")]
    [InlineData("no-handoff", "no-handoff")]
    [InlineData("aborting-handoff", "handoff-aborting")]
    [InlineData("other-handoff", "handoff-mismatch")]
    public void A_refused_commit_publishes_nothing(string change, string refusal)
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var request = Admitted(next, change == "old-generation" ? 1 : 7, 1, handoff: change != "old-generation");
        switch (change)
        {
            case "other-helper": request = request with { Pid = 11 }; break;
            case "writer-deadline": commitTime.Advance(WriterIntent.WriterBudget); break;
            case "pointer-moved": new SlotPointer(Root).Publish(PointerTarget("third")); break;
            case "not-ready": File.Delete(Path.Combine(Root, "watchdog-ready.json")); break;
            case "no-handoff": File.Delete(HandoffFile); break;
            case "aborting-handoff":
                using (var held = new WriterIntent(Root, commitTime).Lock(TimeSpan.FromSeconds(5))!)
                { var handoffs = new BaselineHandoff(Root, commitTime); handoffs.Abort(held, handoffs.Read()!); }
                break;
            case "other-handoff":
                File.WriteAllText(HandoffFile, File.ReadAllText(HandoffFile).Replace("\"HelperStarted\":20", "\"HelperStarted\":21"));
                break;
        }
        var acknowledged = false;

        Assert.Equal(refusal, new UpdateCommitter(Root, commitTime).Commit(request, _ => { acknowledged = true; return Acknowledger; }, Running));

        Assert.False(acknowledged);
        Assert.Null(Transaction);
        using var active = new SlotPointer(Root).Read()!;
        Assert.NotEqual(next, active.Target);
    }

    [Fact]
    public void A_failed_acknowledgment_leaves_the_record_aborting()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var request = Admitted(PointerTarget("new"), 7, 1);

        Assert.Throws<TimeoutException>(() => new UpdateCommitter(Root, commitTime).Commit(request, _ => throw new TimeoutException(), Running));

        Assert.Equal(UpdateTransaction.Phase.Aborting, Transaction!.Phase);
        Assert.Equal(1, new SlotPointer(Root).Generation());
    }

    [Fact]
    public void A_failed_abort_after_a_failed_acknowledgment_reports_both()
    {
        new SlotPointer(Root).Publish(PointerTarget("old"));
        var request = Admitted(PointerTarget("new"), 7, 1);

        var both = Assert.Throws<AggregateException>(() => new UpdateCommitter(Root, commitTime).Commit(request, _ =>
        {
            File.Delete(Path.Combine(Root, "update-txn.json"));
            throw new TimeoutException();
        }, Running));

        Assert.IsType<TimeoutException>(both.InnerExceptions[0]);
        Assert.Equal("transaction-changed", Assert.IsType<InvalidOperationException>(both.InnerExceptions[1]).Message);
        Assert.Equal(1, new SlotPointer(Root).Generation());
    }

    [Fact]
    public async Task A_writer_budget_spent_waiting_for_the_lock_publishes_nothing()
    {
        new SlotPointer(Root).Publish(PointerTarget("old"));
        var request = Admitted(PointerTarget("new"), 7, 1);
        var locked = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        // Another writer holds the lock past the helper's writer deadline, then lets go.
        var other = new Thread(() =>
        {
            using var held = new WriterIntent(Root, commitTime).Lock(TimeSpan.FromSeconds(5))!;
            locked.Set();
            release.Wait();
            commitTime.Advance(WriterIntent.WriterBudget);
        });
        other.Start();
        Assert.True(locked.Wait(TimeSpan.FromSeconds(5)));
        var acknowledged = false;

        var committing = Task.Run(() => new UpdateCommitter(Root, commitTime).Commit(request, _ => { acknowledged = true; return Acknowledger; }, Running));
        await Task.Delay(200);
        release.Set();
        other.Join();

        Assert.Equal("writer-deadline-passed", await committing.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(acknowledged);
        Assert.Null(Transaction);
    }
}
