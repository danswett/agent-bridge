using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Phase = AgentBridge.App.Core.BaselineHandoff.Phase;

public sealed class BaselineHandoffTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("baseline-handoff-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly UpdateTransaction.Pair OldPair = new(100, 200, 101, 201);
    string HandoffFile => Path.Combine(root, "baseline-handoff.json");

    public void Dispose() => Directory.Delete(root, recursive: true);

    // The durable intent as Register writes it (Register's own gates are WriterIntent's tests).
    WriterIntent.Record Intent(long generation = 3)
    {
        var now = time.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, Txn, generation, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
        return intent;
    }

    T Locked<T>(Func<WriterIntent.PackageLock, T> action)
    {
        using var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        return action(held);
    }

    BaselineHandoff Handoffs => new(root, time);

    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");

    void PublishTransaction(WriterIntent.Record intent, UpdateTransaction.Pair? pair = null)
    {
        var next = Next;
        Locked(held =>
        {
            new UpdateTransaction(root, time).Publish(held, intent, new(intent.Transaction, intent.Generation,
                UpdateTransaction.Phase.PendingHealth, "0.2.0", next, null, pair ?? OldPair, intent.UpdateDeadline));
            return 0;
        });
    }

    [Fact]
    public void The_helper_persists_the_intents_identity_and_deadlines_with_the_old_pointer_and_pair()
    {
        var intent = Intent();

        var record = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));

        Assert.Equal(new BaselineHandoff.Record(Txn, 3, Phase.Handoff, 10, 20, intent.UpdateDeadline, intent.WriterDeadline, null, OldPair), record);
        Assert.Equal(record, new BaselineHandoff(root, time).Read());
        Assert.Contains("\"handoff\"", File.ReadAllText(HandoffFile));
        Assert.Equal("handoff-exists", Assert.Throws<InvalidOperationException>(() => Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair))).Message);
    }

    [Theory]
    [InlineData("other-helper", "writer-intent-mismatch")]
    [InlineData("changed-intent", "writer-intent-changed")]
    [InlineData("writer-deadline", "writer-deadline-passed")]
    [InlineData("transaction", "transaction-pending")]
    public void Only_the_admitted_helper_before_its_deadline_persists_a_handoff(string change, string refusal)
    {
        var intent = Intent();
        var pid = 10;
        switch (change)
        {
            case "other-helper": pid = 11; break;
            case "changed-intent": Intent(generation: 4); break;
            case "writer-deadline": time.Advance(WriterIntent.WriterBudget); break;
            case "transaction": PublishTransaction(intent); break;
        }

        var error = Assert.ThrowsAny<Exception>(() => Locked(held => Handoffs.Persist(held, intent, pid, 20, OldPair)));

        Assert.Equal(refusal, Assert.IsType<InvalidOperationException>(error).Message);
        Assert.False(File.Exists(HandoffFile));
    }

    [Fact]
    public void An_abort_needs_the_old_pointer_standing_and_is_never_overwritten()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));

        var aborting = Locked(held => Handoffs.Abort(held, handoff));

        Assert.Equal(handoff with { Phase = Phase.Aborting }, aborting);
        Assert.Equal(aborting, Handoffs.Read());
        Assert.Equal("handoff-already-aborting", Assert.Throws<InvalidOperationException>(() => Locked(held => Handoffs.Abort(held, aborting))).Message);
        Assert.Equal("handoff-changed", Assert.Throws<InvalidOperationException>(() => Locked(held => Handoffs.Abort(held, handoff))).Message);
        Assert.Equal(aborting, Handoffs.Read());
    }

    [Fact]
    public void A_published_switch_is_not_aborted()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        // The pointer moved since the handoff: that is recovery's to handle, never an abort.
        File.WriteAllText(Path.Combine(root, "active-slot.json"),
            $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":3}""");

        Assert.Equal("pointer-changed", Assert.Throws<InvalidOperationException>(() => Locked(held => Handoffs.Abort(held, handoff))).Message);
        Assert.Equal(handoff, Handoffs.Read());
    }

    [Fact]
    public void A_handoff_is_cleared_only_after_its_transaction_takes_over_or_its_abort_is_acknowledged()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        Assert.Equal("no-takeover", Locked(held => Handoffs.Clear(held, handoff)));

        var aborting = Locked(held => Handoffs.Abort(held, handoff));
        Assert.Equal("handoff-changed", Locked(held => Handoffs.Clear(held, handoff)));
        Assert.Equal("abort-not-acknowledged", Locked(held => Handoffs.Clear(held, aborting)));
        Assert.Null(Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));
        Assert.Null(Handoffs.Read());
        Assert.Equal("no-handoff", Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));
    }

    [Fact]
    public void The_transaction_record_taking_over_releases_the_handoff()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        PublishTransaction(intent);

        Assert.Null(Locked(held => Handoffs.Clear(held, handoff)));
        Assert.Null(Handoffs.Read());
    }

    [Fact]
    public void A_transaction_with_another_old_pair_does_not_take_over()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        PublishTransaction(intent, OldPair with { HostStarted = 999 });

        Assert.Equal("no-takeover", Locked(held => Handoffs.Clear(held, handoff)));
        Assert.Equal(handoff, Handoffs.Read());
    }

    [Fact]
    public void An_acknowledged_abort_whose_pointer_moved_since_is_kept_for_recovery()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        var aborting = Locked(held => Handoffs.Abort(held, handoff));
        File.WriteAllText(Path.Combine(root, "active-slot.json"),
            $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":3}""");

        Assert.Equal("pointer-changed", Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));
        Assert.Equal(aborting, Handoffs.Read());
    }

    [Theory]
    [InlineData("phase-number")]
    [InlineData("unknown-member")]
    [InlineData("no-pair")]
    [InlineData("no-old-pointer")]
    [InlineData("old-pointer-not-older")]
    [InlineData("writer-after-update")]
    public void A_damaged_handoff_is_refused_not_trusted(string damage)
    {
        var intent = Intent();
        Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        var node = JsonNode.Parse(File.ReadAllText(HandoffFile))!.AsObject();
        switch (damage)
        {
            case "phase-number": node["Phase"] = 0; break;
            case "unknown-member": node["Extra"] = 1; break;
            case "no-pair": node.Remove("OldPair"); break;
            case "no-old-pointer": node.Remove("OldPointerGeneration"); break;
            case "old-pointer-not-older": node["OldPointerGeneration"] = 3; break;
            case "writer-after-update": node["WriterDeadline"] = node["UpdateDeadline"]!.GetValue<DateTimeOffset>().AddSeconds(1); break;
        }
        File.WriteAllText(HandoffFile, node.ToJsonString(), new UTF8Encoding(false));

        Assert.True(Xunit.Record.Exception(() => Handoffs.Read()) is JsonException or InvalidDataException);
        Assert.Equal("handoff-unreadable", Locked(held => Handoffs.Clear(held, null!)));
    }

    string TransactionFile => Path.Combine(root, "update-txn.json");
    string PointerFile => Path.Combine(root, "active-slot.json");
    void PointerAt(long generation) =>
        File.WriteAllText(PointerFile, $$"""{"Current":{{JsonSerializer.Serialize(Next)}},"Previous":null,"Generation":{{generation}}}""");

    [Theory]
    [InlineData("Transaction")]
    [InlineData("Generation")]
    [InlineData("UpdateDeadline")]
    public void A_transaction_differing_in_identity_or_deadline_does_not_take_over(string field)
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        PublishTransaction(intent);
        var node = JsonNode.Parse(File.ReadAllText(TransactionFile))!.AsObject();
        node[field] = field switch
        {
            "Transaction" => "fedcba9876543210fedcba9876543210",
            "Generation" => 4,
            _ => node["UpdateDeadline"]!.GetValue<DateTimeOffset>().AddSeconds(1),
        };
        File.WriteAllText(TransactionFile, node.ToJsonString(), new UTF8Encoding(false));
        Assert.NotNull(new UpdateTransaction(root, time).Read());

        Assert.Equal("no-takeover", Locked(held => Handoffs.Clear(held, handoff)));
        Assert.Equal(handoff, Handoffs.Read());
    }

    [Fact]
    public void A_slot_layouts_handoff_records_its_pointer_and_aborts_only_while_that_pointer_stands()
    {
        PointerAt(2);
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        Assert.Equal(2, handoff.OldPointerGeneration);

        var aborting = Locked(held => Handoffs.Abort(held, handoff));
        Assert.Null(Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));

        // Again, with the pointer moving after the handoff: no abort, and an earlier abort is not cleared.
        File.Delete(Path.Combine(root, "writer-intent.json"));
        intent = Intent();
        handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        aborting = Locked(held => Handoffs.Abort(held, handoff));
        PointerAt(1);
        Assert.Equal("pointer-changed", Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));
        File.Delete(HandoffFile);
        handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        Assert.Equal(1, handoff.OldPointerGeneration);
        PointerAt(2);
        Assert.Equal("pointer-changed", Assert.Throws<InvalidOperationException>(() => Locked(held => Handoffs.Abort(held, handoff))).Message);
        Assert.Equal(handoff, Handoffs.Read());
    }

    [Fact]
    public void Unreadable_pointer_or_transaction_keeps_the_handoff()
    {
        var intent = Intent();
        var handoff = Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        File.WriteAllText(TransactionFile, "{}");
        Assert.Equal("transaction-unreadable", Locked(held => Handoffs.Clear(held, handoff)));
        File.Delete(TransactionFile);

        var aborting = Locked(held => Handoffs.Abort(held, handoff));
        File.WriteAllText(PointerFile, "{}");
        Assert.Equal("pointer-unreadable", Locked(held => Handoffs.Clear(held, aborting, abortAcknowledged: true)));
        Assert.Equal(aborting, Handoffs.Read());
    }

    [Theory]
    [InlineData("wrong-case-phase")]
    [InlineData("empty")]
    [InlineData("oversized")]
    public void A_malformed_handoff_file_is_refused(string damage)
    {
        var intent = Intent();
        Locked(held => Handoffs.Persist(held, intent, 10, 20, OldPair));
        var text = File.ReadAllText(HandoffFile);
        File.WriteAllText(HandoffFile, damage switch
        {
            "wrong-case-phase" => text.Replace("\"handoff\"", "\"Handoff\""),
            "empty" => "",
            // Still a valid record, only too long.
            _ => text + new string(' ', 4096),
        }, new UTF8Encoding(false));

        var refused = Xunit.Record.Exception(() => Handoffs.Read());
        Assert.True(damage == "oversized" ? refused is InvalidDataException : refused is JsonException or InvalidDataException);
    }
}
