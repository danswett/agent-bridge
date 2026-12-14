using System.Text.Json;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U4 N4a: the root observer acknowledges a published record, bound to it and to itself, without the committer's lock.
public sealed class UpdateAcknowledgmentTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("update-ack-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly UpdateTransaction.Record Record = new("0123456789abcdef0123456789abcdef", 3, UpdateTransaction.Phase.PendingHealth, "0.2.0",
        Next, null, new(100, 200, 101, 201), new DateTimeOffset(2026, 12, 13, 12, 1, 0, TimeSpan.Zero));
    static readonly UpdateObserver.Identity Observer = new(41, 410);

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task The_committer_hears_the_observer_that_acknowledged_its_record()
    {
        var acks = new UpdateAcknowledgment(root, time);
        acks.Acknowledge(Record, Observer);

        Assert.True(acks.Acknowledged(Record));
        Assert.Equal(Observer, await acks.WaitAsync(Record, time.GetUtcNow().AddSeconds(5), TimeSpan.FromMilliseconds(100)));
    }

    [Theory]
    [InlineData("another-transaction")]
    [InlineData("another-generation")]
    [InlineData("damaged")]
    [InlineData("partial")]
    [InlineData("none")]
    public async Task Anything_but_this_records_acknowledgment_is_none(string ack)
    {
        var path = Path.Combine(root, UpdateAcknowledgment.FileName);
        switch (ack)
        {
            case "another-transaction": new UpdateAcknowledgment(root, time).Acknowledge(Record with { Transaction = "fedcba9876543210fedcba9876543210" }, Observer); break;
            case "another-generation": new UpdateAcknowledgment(root, time).Acknowledge(Record with { Generation = 2 }, Observer); break;
            case "damaged": File.WriteAllText(path, "{damaged"); break;
            case "partial": File.WriteAllText(path, JsonSerializer.Serialize(new { Record.Transaction, Record.Generation })); break;
        }
        var acks = new UpdateAcknowledgment(root, time);

        Assert.False(acks.Acknowledged(Record));
        var waiting = acks.WaitAsync(Record, time.GetUtcNow().AddSeconds(1), TimeSpan.FromMilliseconds(250));
        for (var i = 0; i < 10 && !waiting.IsCompleted; i++) { time.Advance(TimeSpan.FromMilliseconds(250)); await Task.Delay(5); }
        Assert.Null(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

// The committer's lock held while its observer acknowledges: the real observer step does it without the lock, and the
// pointer moves.
public sealed partial class SlotPreparationTests
{
    [Fact]
    public void A_committer_waiting_under_its_lock_is_acknowledged_by_the_observer_and_commits()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var request = Admitted(next, 7, 1);
        var looked = "";

        var refusal = new UpdateCommitter(Root, commitTime).Commit(request, record =>
        {
            // The observer's look, on its own thread while the committer holds the lock: it acknowledges, then finds the lock held.
            looked = Task.Run(() => new UpdateObserverLoop(Root, Root, commitTime, _ => { }) { Self = Acknowledger, LockWait = TimeSpan.FromMilliseconds(50) }
                .StepAsync(new(_ => throw new InvalidOperationException(), (_, _) => true, new(_ => false, _ => false, _ => { }), _ => false, (_, _) => true), CancellationToken.None))
                .GetAwaiter().GetResult();
            // The look is done: its acknowledgment is there now or never (no waiting on a clock that does not move).
            return new UpdateAcknowledgment(Root, commitTime).WaitAsync(record, commitTime.GetUtcNow(), TimeSpan.FromMilliseconds(50)).GetAwaiter().GetResult();
        }, Running);

        Assert.Equal((null, "lock-held"), (refusal, looked));
        using var active = new SlotPointer(Root).Read()!;
        Assert.Equal((next, (long?)7), (active.Target, active.Generation));
    }
}
